using Brutal.ImGuiApi;
using Brutal.Strings;

namespace MinecraftKSA;

internal static class McMenu
{
    private static MinecraftKsaMod? _owner;
    private static bool _loggedFirstDraw;

    public static void Attach(MinecraftKsaMod owner) => _owner = owner;
    public static void Detach() => _owner = null;

    public static void Draw()
    {
        var mod = _owner;
        if (mod is null) return;

        if (!_loggedFirstDraw)
        {
            _loggedFirstDraw = true;
            McLog.Line("menu hook fired (Program.DrawProgramMenusHook postfix)");
        }

        if (!ImGui.BeginMenu((ImString)"Minecraft")) return;

        // Exclusive display switch.
        if (ImGui.MenuItem((ImString)"ImGui window", default,
                McDebug.Display == McDisplayMode.Window))
            mod.SetDisplay(McDisplayMode.Window);

        if (ImGui.MenuItem((ImString)"In-world screen", default,
                McDebug.Display == McDisplayMode.World))
            mod.SetDisplay(McDisplayMode.World);

        if (ImGui.MenuItem((ImString)"World screen settings", default,
                McWorldScreen.SettingsOpen))
            McWorldScreen.SettingsOpen = !McWorldScreen.SettingsOpen;

        ImGui.Separator();

        bool tex = McDebug.Texture;
        if (ImGui.MenuItem((ImString)"Texture upload", default, ref tex, mod.SessionRunning))
        {
            McDebug.Texture = tex;
            McLog.Line($"McDebug.Texture = {tex}");
        }

        bool log = MinecraftKsaMod.LoggingEnabled;
        if (ImGui.MenuItem((ImString)"Logging", default, ref log))
        {
            MinecraftKsaMod.LoggingEnabled = log;
            Console.WriteLine($"[MinecraftKSA] logging = {log}");
            if (log) McLog.Line("logging enabled");
        }

        ImGui.Separator();

        if (ImGui.MenuItem((ImString)"Dump texture API"))
            Safe(McTextureProbe.Dump, "texture probe");
        if (ImGui.MenuItem((ImString)"Dump platform textures"))
            Safe(McTextureProbe.DumpTextures, "platform texture probe");
        if (ImGui.MenuItem((ImString)"Open log folder"))
            McLog.OpenFolder();

        ImGui.EndMenu();
    }

    private static void Safe(Action a, string what)
    {
        try { a(); }
        catch (Exception ex) { McLog.Error(what, ex); }
    }
}