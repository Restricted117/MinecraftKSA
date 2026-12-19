using System.Reflection;
using HarmonyLib;
using StarMap.API;
using StarMap.API.Services;
using KSA;

namespace MinecraftKSA;

[StarMapMod]
public sealed class MinecraftKsaMod
{
    private const int GameWidth = 854;
    private const int GameHeight = 480;
    private const string HarmonyId = "MinecraftKSA.MenuHook";

    /// Verbose logging switch. Toggled from the debug window.
    /// Fatal exceptions are logged regardless of this.
    public static bool LoggingEnabled = false;

    private readonly IPatchService _patches;

    private IDisposable? _cursorPatch, _cursorPosPatch, _mousePatch, _scrollPatch;
    private Harmony? _harmony;
    private McGameThread? _game;
    private McWindow? _window;
    private string _modDir = "";
    private bool _contextCreated;

    public MinecraftKsaMod(IPatchService patches) => _patches = patches;

    internal bool SessionRunning => _game is not null && !_game.Quit;
    internal bool WindowOpen => _window?.Open == true;

    private static void Log(string m) { Console.WriteLine($"[MinecraftKSA] {m}"); McLog.Line(m); }

    [StarMapImmediateLoad]
    public void OnImmediateLoad(Mod definingMod)
    {
        _modDir = Path.GetDirectoryName(typeof(MinecraftKsaMod).Assembly.Location) ?? "";
        McLog.Init();
        McLog.Line($"mod dir: {_modDir}");

        // NOT gated on LoggingEnabled. A crash with logging off previously
        // produced no stack at all.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            McLog.Error("UnhandledException",
                e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "?"));
        };

        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            var n = e.Exception.GetType().Name;
            if (n is "VkResultError" or "SEHException" or "AccessViolationException"
                  or "DllNotFoundException" or "EntryPointNotFoundException"
                  or "NullReferenceException")
                McLog.Line($"first-chance {e.Exception.GetType().FullName}: {e.Exception.Message}");
        };
    }

    [StarMapAllModsLoaded]
    public void OnAllModsLoaded()
    {
        McLog.Line($"GPU total VRAM: {Program.TotalVideoMemory}");
        McMenu.Attach(this);

        try
        {
            var hook = typeof(Program).GetMethod("DrawProgramMenusHook",
                BindingFlags.Instance | BindingFlags.Public);
            var postfix = typeof(McMenu).GetMethod(nameof(McMenu.Draw),
                BindingFlags.Static | BindingFlags.Public);

            if (hook is null || postfix is null)
            {
                McLog.Line("DrawProgramMenusHook or McMenu.Draw not found; menu not installed");
            }
            else
            {
                _harmony = new Harmony(HarmonyId);
                _harmony.Patch(hook, postfix: new HarmonyMethod(postfix));
                McLog.Line("menu hook installed");
            }
        }
        catch (Exception ex) { McLog.Error("menu hook install", ex); }

        const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // false => skip the original. Either surface owning the mouse counts.
        bool Skip() => !(_window?.Captured == true || McWorldScreen.Captured);

        void Patch(string name, ref IDisposable? slot)
        {
            var m = typeof(Program).GetMethod(name, inst);
            if (m is null) { McLog.Line($"{name} not found; patch skipped"); return; }
            slot = _patches.RegisterInstanceVoidPatch<Program>(
                IPatchService.PatchType.Prefix, m, (args, i) => Skip());
        }

        Patch("OnFrameController", ref _cursorPatch);
        Patch("OnCursorPos", ref _cursorPosPatch);
        Patch("OnMouseButton", ref _mousePatch);
        Patch("OnScroll", ref _scrollPatch);

        // World panels: their own Harmony instance, a render postfix on
        // SuperMeshRenderSystem.RenderTranslucencyPass and a light postfix on
        // Vehicle.OnPreRender.
        McWorldScreen.RequestPlay = PlayMinecraft;
        McWorldScreen.RequestDisplay = SetDisplay;
        McWorldScreen.Install();
    }

    /// A world plate's Play button, or the Screen Spawner's Play button.
    private void PlayMinecraft()
    {
        try
        {
            EnsureStarted();
            McDebug.Texture = true;
            Log("Play Minecraft");
        }
        catch (Exception ex) { McLog.Error("PlayMinecraft", ex); }
    }

    /// Exclusive display switch, driven from the Screen Spawner radios. World
    /// mode starts stopped so the plates / no-signal cards are what you see.
    internal void SetDisplay(McDisplayMode mode)
    {
        try
        {
            EnsureStarted();
            McDebug.Display = mode;
            if (mode == McDisplayMode.World)
            {
                McDebug.Texture = false;
                if (_window is not null) _window.Open = false;
            }
            else if (_window is not null)
            {
                _window.Open = true;
            }
            Log($"display -> {mode}");
        }
        catch (Exception ex) { McLog.Error("SetDisplay", ex); }
    }

    internal void ToggleWindow() => SetDisplay(McDisplayMode.Window);

    /// Drops the game thread + window but keeps the GL context alive, so
    /// mc_init can run again without invalidating the C-side texture caches.
    private void TeardownSession()
    {
        McDebug.Texture = false;
        McWorldScreen.Game = null;
        McWorldScreen.ClearTexture();
        _window?.Dispose(); _window = null;
        _game?.Dispose(); _game = null;

        // After the window is gone: point the part's bindless slot back at the
        // placeholder, release the flipped texture, and forget the handle so a
        // reloaded asset re-resolves.
        McMonitorPart.ResetTexture();
    }

    private void EnsureStarted()
    {
        if (_game is not null && _game.Quit)
        {
            Log("previous session quit — restarting");
            TeardownSession();
        }
        if (_game is not null) return;

        if (!_contextCreated)
        {
            Log($"mc_create_context({GameWidth},{GameHeight})");
            if (McNative.mc_create_context(GameWidth, GameHeight) == 0)
            { Log("mc_create_context FAILED"); return; }
            _contextCreated = true;
            Log("mc_create_context ok");
        }

        _game = new McGameThread(
            Path.Combine(_modDir, "resources"),
            Path.Combine(_modDir, "saves"),
            GameWidth, GameHeight);
        _window = new McWindow(_game);
        McWorldScreen.Game = _game;
        Log("session started");
    }

    [StarMapAfterGui]
    public void OnAfterGui(double dt)
    {
        if (McDebug.ShuttingDown) return;

        try { _window?.Draw(dt); }
        catch (Exception ex) { McLog.Error("OnAfterGui", ex); }

        // Part sync, curved-mesh build, nearest-hit interaction, Screen Spawner.
        try { McWorldScreen.OnFrame(); }
        catch (Exception ex) { McLog.Error("WorldScreen", ex); }

        try { McMenu.DrawDebugWindow(); }
        catch (Exception ex) { McLog.Error("DebugWindow", ex); }
    }

    [StarMapUnload]
    public void Unload()
    {
        // FIRST. Program.Dispose ends with Glfw.Terminate, after destroying
        // every TextureReference and the renderer. Everything below checks this
        // flag before touching GLFW or the device.
        McDebug.ShuttingDown = true;

        Log("Unload begin");

        McMenu.Detach();
        try { _harmony?.UnpatchAll(HarmonyId); }
        catch (Exception ex) { McLog.Error("unpatch menu", ex); }
        _harmony = null;

        _cursorPatch?.Dispose();
        _cursorPosPatch?.Dispose();
        _mousePatch?.Dispose();
        _scrollPatch?.Dispose();

        // Before TeardownSession: the world renderer's descriptor sets still
        // reference the texture view. Uninstall skips device work when shutting
        // down.
        McWorldScreen.Uninstall();

        TeardownSession();

        if (_contextCreated)
        {
            try { McNative.mc_destroy_context(); }
            catch (Exception ex) { McLog.Error("mc_destroy_context", ex); }
            _contextCreated = false;
        }

        Log("Unload end");
        McLog.Shutdown();
    }
}