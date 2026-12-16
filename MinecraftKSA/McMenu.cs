using Brutal.ImGuiApi;
using Brutal.Strings;
using KSA;

namespace MinecraftKSA;

/// The mod's menu, drawn inside KSA's own menu bar from a Harmony postfix on
/// Program.DrawProgramMenusHook(). Runs on the main thread inside a live ImGui
/// frame — the correct place for mc_create_context / mc_destroy_context.
internal static class McMenu
{
    private static MinecraftKsaMod? _owner;
    private static bool _loggedFirstDraw;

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

        // Exactly one display at a time.
        if (ImGui.MenuItem((ImString)"ImGui window", default,
                McDebug.Display == McDisplayMode.Window))
            mod.SetDisplay(McDisplayMode.Window);

        if (ImGui.MenuItem((ImString)"In-world screens", default,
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

        if (ImGui.MenuItem((ImString)"Dump monitor part"))
            Safe(DumpMonitorPart, "monitor part probe");

        if (ImGui.MenuItem((ImString)"Dump texture API"))
            Safe(McTextureProbe.Dump, "texture probe");

        if (ImGui.MenuItem((ImString)"Dump platform textures"))
            Safe(McTextureProbe.DumpTextures, "platform texture probe");

        if (ImGui.MenuItem((ImString)"Open log folder"))
            McLog.OpenFolder();

        ImGui.EndMenu();
    }

    /// Names which link in the asset chain broke. A part can be defined
    /// correctly and still never appear: any unresolved Ref sets LoadFailed,
    /// which sets IsHidden, which removes it from the palette with no error.
    private static void DumpMonitorPart()
    {
        // AllEditorTagDefinitions isn't exposed to mods. Get<T> throws on an
        // unknown id, which is the same signal we wanted from the enumeration.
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

        if (p is null)
        {
            McLog.Line("McMonitor: resolved to null");
            return;
        }

        // IsHidden already folds in LoadFailed, and is the actual palette gate.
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