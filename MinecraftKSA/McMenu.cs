using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using KSA;

namespace MinecraftKSA;

/// The mod's menu bar entry plus its debug window.
///
/// Draw() is a Harmony postfix on Program.DrawProgramMenusHook(). DrawDebugWindow()
/// is called from the mod's OnAfterGui — it cannot be folded into Draw(), because
/// ImGui does not allow opening a window inside a menu bar.
///
/// Display mode lives in the Screen Spawner window, and texture upload is driven
/// by Play / capture state, so neither appears here.
internal static class McMenu
{
    private static MinecraftKsaMod? _owner;
    private static bool _loggedFirstDraw;

    /// Debug window visibility. Toggled from the menu, drawn from OnAfterGui.
    public static bool DebugOpen;

    public static void Attach(MinecraftKsaMod owner) => _owner = owner;
    public static void Detach() => _owner = null;

    /// Harmony postfix target. Must be public static void, no args.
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

        if (ImGui.MenuItem((ImString)"Screen Spawner", default, McWorldScreen.SettingsOpen))
            McWorldScreen.SettingsOpen = !McWorldScreen.SettingsOpen;

        if (ImGui.MenuItem((ImString)"Debug window", default, DebugOpen))
            DebugOpen = !DebugOpen;

        ImGui.EndMenu();
    }

    // ================= debug window =================

    public static void DrawDebugWindow()
    {
        if (!DebugOpen) return;

        ImGui.SetNextWindowSize(new float2(460, 560), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin((ImString)"Minecraft Debug", ref DebugOpen, ImGuiWindowFlags.None))
        { ImGui.End(); return; }

        ImGui.SeparatorText((ImString)"Display");
        ImGui.Text((ImString)$"mode: {McWorldScreen.ModeText}");
        ImGui.Text((ImString)$"texture upload: {McDebug.Texture}");
        ImGui.Text((ImString)$"shutting down: {McDebug.ShuttingDown}");

        ImGui.SeparatorText((ImString)"Session");
        if (McWorldScreen.Game is { } g)
        {
            ImGui.Text((ImString)$"ready={g.Ready} quit={g.Quit} grabbed={g.GameGrabbed}");
            ImGui.Text((ImString)$"res={g.Width}x{g.Height} fpsLimit={g.TargetFps}");
            int err = g.LastGlError;
            if (err != 0) ImGui.Text((ImString)$"GL {err} @ {McNative.GlErrorWhere}");
        }
        else ImGui.Text((ImString)"no session");

        ImGui.Text((ImString)$"texture: {McTexture.LastInfo}");

        ImGui.SeparatorText((ImString)"World screens");
        ImGui.Text((ImString)$"instances: {McWorldScreen.Instances.Count}");
        ImGui.Text((ImString)$"captured: {McWorldScreen.Captured}");
        ImGui.Text((ImString)McWorldScreen.Status);
        ImGui.TextWrapped((ImString)McWorldScreen.RayDebug);
        ImGui.TextWrapped((ImString)McWorldScreen.LightDebug);

        ImGui.SeparatorText((ImString)"Logging");
        bool log = MinecraftKsaMod.LoggingEnabled;
        if (ImGui.Checkbox((ImString)"Verbose logging", ref log))
        {
            MinecraftKsaMod.LoggingEnabled = log;
            Console.WriteLine($"[MinecraftKSA] logging = {log}");
            if (log) McLog.Line("logging enabled");
        }
        ImGui.TextWrapped((ImString)"Fatal exceptions are logged regardless of this.");

        if (ImGui.Button((ImString)"Open log folder")) McLog.OpenFolder();

        ImGui.SeparatorText((ImString)"Probes");
        if (ImGui.Button((ImString)"Dump monitor part"))
            Safe(DumpMonitorPart, "monitor part probe");
        if (ImGui.Button((ImString)"Dump texture API"))
            Safe(McTextureProbe.Dump, "texture probe");
        if (ImGui.Button((ImString)"Dump platform textures"))
            Safe(McTextureProbe.DumpTextures, "platform texture probe");

        ImGui.End();
    }

    /// Names which link in the asset chain broke. A part can be defined
    /// correctly and still never appear: any unresolved Ref sets LoadFailed,
    /// which sets IsHidden, which removes it from the palette with no error.
    private static void DumpMonitorPart()
    {
        // ModLibrary.AllEditorTagDefinitions isn't exposed to mods. Get<T>
        // throws on an unknown id, which is the same signal we wanted from
        // enumerating the registry.
        try
        {
            var tagDef = ModLibrary.Get<EditorTagDefinition>("Minecraft");
            McLog.Line($"EditorTagDef 'Minecraft': registered, NotaCategory={tagDef.NotaCategory}");
        }
        catch
        {
            McLog.Line("EditorTagDef 'Minecraft': NOT REGISTERED");
            McLog.Line("  -> XML not copied to output, not listed in mod.toml assets, or parse failed.");
        }

        PartTemplate p;
        try
        {
            p = ModLibrary.Get<PartTemplate>("McMonitor");
        }
        catch
        {
            McLog.Line("McMonitor: NOT REGISTERED (XML not loaded or parse failed)");
            return;
        }

        if (p is null) { McLog.Line("McMonitor: resolved to null"); return; }

        McLog.Line($"McMonitor: IsSubPart={p.IsSubPart} IsHidden={p.IsHidden}");
        McLog.Line($"  Tags={p.EditorTags.Count} Connectors={p.Connectors.Count} " +
                   $"SubParts={p.SubPartInstances.Count} Components={p.Components.Count} " +
                   $"Masses={p.InertMasses.Count}");

        foreach (var t in p.EditorTags)
            McLog.Line($"  tag: {t.Tag}");

        if (p.IsHidden)
            McLog.Line("  IsHidden -> removed from palette. A Ref failed to resolve, or the Hidden tag is set.");
        else if (p.IsSubPart)
            McLog.Line("  IsSubPart -> excluded from palette. Declare as <Part>, not <SubPart>.");
        else if (p.EditorTags.Count == 0)
            McLog.Line("  No tags resolved -> only visible under 'All'. Check the EditorTag Ref.");
        else
            McLog.Line("  Looks placeable. Surface-mount only: place a command pod first, then switch category.");
    }

    private static void Safe(Action a, string what)
    {
        try { a(); }
        catch (Exception ex) { McLog.Error(what, ex); }
    }
}