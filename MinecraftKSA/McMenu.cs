using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using KSA;
using System.Text;
using System.Text.Json;

namespace MinecraftKSA;

/// The mod's menu bar entry plus its debug window.
///
/// Draw() is a Harmony postfix on Program.DrawProgramMenusHook(). DrawDebugWindow()
/// is called from the mod's OnAfterGui — it cannot be folded into Draw(), because
/// ImGui does not allow opening a window inside a menu bar.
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

        if (Program.IsEditorOpen)
            return;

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

        // Centre on first appearance, and keep the default height on screen.
        float2 screen = float2.Unpack(Program.GetWindow().Size);
        ImGui.SetNextWindowSize(new float2(420f, MathF.Min(560f, MathF.Max(280f, screen.Y - 80f))),
                                ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + screen * 0.5f,
                               ImGuiCond.FirstUseEver,
                               new float2?(new float2(0.5f, 0.5f)));

        ImGui.SetNextWindowSize(new float2(470, 660), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin((ImString)"Minecraft Debug", ref DebugOpen, ImGuiWindowFlags.None))
        { ImGui.End(); return; }

        ImGui.SeparatorText((ImString)"Display");
        ImGui.Text((ImString)$"mode: {McWorldScreen.ModeText}");
        ImGui.Text((ImString)$"texture upload: {McDebug.Texture}");
        ImGui.Text((ImString)$"part screen: {McMonitorPart.TextureStatus}");
        ImGui.Text((ImString)$"part pick: {McMonitorPart.HitStatus}");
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
        int proxies = 0, free = 0;
        foreach (var s in McWorldScreen.Instances)
            if (s.HitOnly) proxies++; else free++;
        ImGui.Text((ImString)$"instances: {McWorldScreen.Instances.Count}  ({free} free, {proxies} part)");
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

        if (ImGui.Button((ImString)"Dump monitor pick"))
            Safe(DumpMonitorPick, "monitor pick probe");

        // Must match the MeshAtlas Path in McMonitorAssets.xml.
        if (ImGui.Button((ImString)"Dump GLB mesh names"))
            Safe(() => DumpGlbMeshNames("Meshes/McMonitor.glb"), "glb probe");

        if (ImGui.Button((ImString)"Dump texture API"))
            Safe(McTextureProbe.Dump, "texture probe");
        if (ImGui.Button((ImString)"Dump platform textures"))
            Safe(McTextureProbe.DumpTextures, "platform texture probe");

        ImGui.End();
    }

    // ================= monitor part probe =================

    /// IsHidden = LoadFailed || EditorTags.Contains(Hidden). With one tag that
    /// isn't Hidden, IsHidden means LoadFailed — something the part references
    /// didn't resolve. Probing each asset by id names which one.
    ///
    /// ModLibrary.Get<T>(id) is reachable from mods; the All* registry
    /// properties (AllParts, AllEditorTagDefinitions) are not, despite KSA
    /// using them internally. Everything here goes through Get<T>.
    private static void DumpMonitorPart()
    {
        McLog.Line("=== monitor part probe ===");

        PartTemplate p;
        try { p = ModLibrary.Get<PartTemplate>("McMonitor"); }
        catch (Exception ex) { McLog.Line($"McMonitor: NOT REGISTERED ({ex.Message})"); return; }
        if (p is null) { McLog.Line("McMonitor: null"); return; }

        bool hiddenTag = p.EditorTags.Contains(EditorTag.Hidden);
        McLog.Line($"McMonitor: IsSubPart={p.IsSubPart} IsHidden={p.IsHidden} HiddenTag={hiddenTag}");
        McLog.Line($"  Tags={p.EditorTags.Count} Connectors={p.Connectors.Count} " +
                   $"SubParts={p.SubPartInstances.Count} Components={p.Components.Count} " +
                   $"Masses={p.InertMasses.Count}");
        foreach (var t in p.EditorTags) McLog.Line($"  tag: {t.Tag}");

        if (p.IsHidden && !hiddenTag)
            McLog.Line("  => LoadFailed is set; a referenced asset did not load.");

        Probe("Part 'McMonitor_Housing'", () => ModLibrary.Get<PartTemplate>("McMonitor_Housing"));
        Probe("Part 'McMonitor_Screen'", () => ModLibrary.Get<PartTemplate>("McMonitor_Screen"));

        // Controls: if these also fail, Get<MeshReference> is the wrong lookup.
        Probe("Mesh 'Box' (control)", () => ModLibrary.Get<MeshReference>("Box"));
        Probe("Mesh 'CoreFuelTankA_Subpart_Skin1W1HA' (control)",
              () => ModLibrary.Get<MeshReference>("CoreFuelTankA_Subpart_Skin1W1HA"));

        Probe("Mesh 'MonitorHousing'", () => ModLibrary.Get<MeshReference>("MonitorHousing"));
        Probe("Mesh 'MonitorHousing_Vm'", () => ModLibrary.Get<MeshReference>("MonitorHousing_Vm"));
        Probe("Mesh 'Screen'", () => ModLibrary.Get<MeshReference>("Screen"));

        Probe("Tex 'McScreenPlaceholder'", () => ModLibrary.Get<TextureReference>("McScreenPlaceholder"));
        Probe("Tex 'McBlack'", () => ModLibrary.Get<TextureReference>("McBlack"));
        Probe("Tex 'DefaultAlbedo'", () => ModLibrary.Get<TextureReference>("DefaultAlbedo"));
        Probe("Tex 'DefaultNormalMap'", () => ModLibrary.Get<TextureReference>("DefaultNormalMap"));
        Probe("Tex 'DefaultPbrMap'", () => ModLibrary.Get<TextureReference>("DefaultPbrMap"));

        Probe("Mat 'McMonitorHousingMaterial'", () => ModLibrary.Get<PbrMaterialReference>("McMonitorHousingMaterial"));
        Probe("Mat 'McMonitorScreenMaterial'", () => ModLibrary.Get<PbrMaterialReference>("McMonitorScreenMaterial"));

        // The bindless slot the screen material samples.
        try
        {
            var tex = ModLibrary.Get<TextureReference>("McScreenPlaceholder");
            McLog.Line($"  placeholder: IsBound={tex.IsBound} handle={tex.BindlessHandle} " +
                       $"{tex.Width}x{tex.Height}");
        }
        catch (Exception ex) { McLog.Line($"  placeholder: FAILED ({ex.Message})"); }

        McLog.Line($"  texture: {McMonitorPart.TextureStatus}");
        McLog.Line($"  pick:    {McMonitorPart.HitStatus}");
    }

    /// Logs ex.Message so a genuine miss and an unsupported-type lookup read
    /// differently — the latter says "not implemented for modlibrary".
    private static void Probe(string label, Func<object> get)
    {
        try
        {
            object a = get();
            if (a is null) { McLog.Line($"  {label}: null"); return; }
            string extra = a switch
            {
                MeshReference m => $" prims={m.PrimitiveCount} interleaved={(m.DeviceMeshesInterleaved != null)}",
                PartTemplate pt => $" IsSubPart={pt.IsSubPart} IsHidden={pt.IsHidden}",
                _ => "",
            };
            McLog.Line($"  {label}: OK{extra}");
        }
        catch (Exception ex) { McLog.Line($"  {label}: FAILED ({ex.Message})"); }
    }

    // ================= monitor pick probe =================

    /// RayCastEgoSubPart returns false immediately when the subpart has no
    /// MeshViewModule, so that's the first thing to check. Reports every
    /// subpart's MeshView count, then the live proxy state.
    private static void DumpMonitorPick()
    {
        McLog.Line("=== monitor pick probe ===");
        McLog.Line($"  mesh cache: {McMonitorPart.HitStatus}");
        McLog.Line($"  follow parts: {McMonitorPart.FollowParts}");

        int proxies = 0;
        foreach (var s in McWorldScreen.Instances)
        {
            if (!s.HitOnly) continue;
            proxies++;
            McLog.Line($"  proxy '{s.Name}' veh='{s.HostVehicle?.Id}' part={s.PartInstanceId} " +
                       $"hovered={s.Hovered} d={s.DistanceM:F2} uv=({s.U:F3},{s.V:F3})");
        }
        McLog.Line($"  proxies: {proxies}");

        if (Universe.CurrentSystem is not { } system)
        {
            McLog.Line("  no system instantiated");
            return;
        }

        int parts = 0;
        foreach (Astronomical a in system.All.AsSpan())
        {
            if (a is not Vehicle v || v.IsDisposed || v is KittenEva) continue;
            foreach (Part p in v.Parts.Parts)
            {
                if (p.Template.Id != McMonitorPart.TemplateId) continue;
                parts++;
                McLog.Line($"  part {p.InstanceId} on '{v.Id}':");
                foreach (Part sub in p.SubParts)
                {
                    var views = sub.Modules.Get<MeshViewModule>();
                    McLog.Line($"    sub '{sub.Template.Id}' MeshView={views.Length}" +
                               (views.Length == 0 ? "  <- NOT PICKABLE" : ""));
                }
            }
        }
        McLog.Line($"  monitor parts in system: {parts}");
        if (parts > 0 && proxies == 0)
            McLog.Line("  parts exist but no proxies - is FollowParts off, or the editor open?");
    }

    // ================= GLB probe =================

    /// Reads the GLB off disk, lists the mesh names actually inside it, and
    /// reports each mesh's POSITION extent. A flat quad has zero thickness on
    /// exactly one axis, and that axis is its normal — so flatAxis tells you
    /// the required rotation without guessing:
    ///   Z -> plane in XY, normal +/-Z, no rotation needed
    ///   Y -> plane in XZ, normal +/-Y, rotate about X
    ///   X -> plane in YZ, normal +/-X, rotate about Y
    private static void DumpGlbMeshNames(string relPath)
    {
        string dir = System.IO.Path.GetDirectoryName(typeof(McMenu).Assembly.Location) ?? "";
        string full = System.IO.Path.Combine(dir, relPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        McLog.Line($"GLB probe: {full}");

        if (!System.IO.File.Exists(full))
        {
            McLog.Line("  FILE NOT FOUND");
            string meshDir = System.IO.Path.GetDirectoryName(full) ?? "";
            if (System.IO.Directory.Exists(meshDir))
                foreach (var f in System.IO.Directory.GetFiles(meshDir))
                    McLog.Line($"  present: {System.IO.Path.GetFileName(f)}");
            else
                McLog.Line($"  directory missing: {meshDir}");
            return;
        }

        byte[] b = System.IO.File.ReadAllBytes(full);
        if (b.Length < 20) { McLog.Line($"  too short to be a GLB ({b.Length} bytes)"); return; }

        uint magic = BitConverter.ToUInt32(b, 0);
        if (magic != 0x46546C67u)   // "glTF" little-endian
        {
            McLog.Line($"  not a GLB (magic 0x{magic:X8}) - probably a .gltf text file");
            return;
        }

        McLog.Line($"  GLB v{BitConverter.ToUInt32(b, 4)}, {b.Length} bytes");

        int off = 12;
        while (off + 8 <= b.Length)
        {
            uint len = BitConverter.ToUInt32(b, off);
            uint type = BitConverter.ToUInt32(b, off + 4);
            off += 8;
            if (off + (int)len > b.Length) break;

            if (type == 0x4E4F534Au)   // "JSON"
            {
                try
                {
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(b, off, (int)len));

                    if (doc.RootElement.TryGetProperty("meshes", out var meshes))
                    {
                        bool hasAcc = doc.RootElement.TryGetProperty("accessors", out var accessors);
                        int i = 0;
                        foreach (var m in meshes.EnumerateArray())
                        {
                            string name = m.TryGetProperty("name", out var n) ? n.GetString() ?? "?" : "?";
                            int prims = m.TryGetProperty("primitives", out var p) ? p.GetArrayLength() : 0;

                            string extent = "";
                            if (prims > 0 && hasAcc &&
                                m.GetProperty("primitives")[0].TryGetProperty("attributes", out var attrs) &&
                                attrs.TryGetProperty("POSITION", out var posIdx))
                            {
                                int ai = posIdx.GetInt32();
                                if (ai >= 0 && ai < accessors.GetArrayLength())
                                {
                                    var acc = accessors[ai];
                                    if (acc.TryGetProperty("min", out var mn) &&
                                        acc.TryGetProperty("max", out var mx) &&
                                        mn.GetArrayLength() == 3 && mx.GetArrayLength() == 3)
                                    {
                                        double n0 = mn[0].GetDouble(), n1 = mn[1].GetDouble(), n2 = mn[2].GetDouble();
                                        double x0 = mx[0].GetDouble(), x1 = mx[1].GetDouble(), x2 = mx[2].GetDouble();

                                        string flat = "?";
                                        if (Math.Abs(x0 - n0) < 1e-6) flat = "X";
                                        else if (Math.Abs(x1 - n1) < 1e-6) flat = "Y";
                                        else if (Math.Abs(x2 - n2) < 1e-6) flat = "Z";

                                        extent = $" min=({n0:F3},{n1:F3},{n2:F3})" +
                                                 $" max=({x0:F3},{x1:F3},{x2:F3})" +
                                                 $" flatAxis={flat}";
                                    }
                                }
                            }
                            McLog.Line($"  mesh[{i++}] '{name}' prims={prims}{extent}");
                        }
                        if (i == 0) McLog.Line("  'meshes' array is empty");
                    }
                    else McLog.Line("  JSON has no 'meshes' array");

                    // A real .glb embeds its buffer; a uri means .gltf export.
                    if (doc.RootElement.TryGetProperty("buffers", out var bufs))
                        foreach (var buf in bufs.EnumerateArray())
                            if (buf.TryGetProperty("uri", out var u))
                                McLog.Line($"  WARNING: buffer uri '{u.GetString()}' - re-export as .glb");
                }
                catch (Exception ex) { McLog.Line($"  JSON parse failed: {ex.Message}"); }
            }
            off += (int)len;
        }
    }

    private static void Safe(Action a, string what)
    {
        try { a(); }
        catch (Exception ex) { McLog.Error(what, ex); }
    }
}