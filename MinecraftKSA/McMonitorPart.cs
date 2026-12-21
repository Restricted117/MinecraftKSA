using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Render.Mesh;
using Brutal.Strings;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using RenderCore;
using System.Reflection;

namespace MinecraftKSA;

/// Everything about the Minecraft monitor part.
///
/// RENDERING: the screen subpart's geometry is drawn by McWorldScreen with the
/// same unlit technique the free screens use. That buys point sampling and
/// exact brightness; the part-model pipeline binds one linear/aniso sampler for
/// every part, which softens Minecraft's pixel art. The engine also draws the
/// placeholder underneath, which is what shows in the editor — our quad sits
/// 2 mm proud of it in flight.
///
/// GEOMETRY: cached per MeshReference, so monitor variants that share a screen
/// mesh share one cache entry, and variants with different meshes each get
/// their own. Positions/UVs/indices serve picking, bounds and the light normal.
///
/// INTERACTION: each monitor part gets a hit-only McWorldScreen.Screen proxy.
/// Hover, Play-click, capture and raw input all run through the existing
/// free-screen path. Picking uses Part.RayCastEgoSubPart; UV comes from
/// barycentric interpolation of the real mesh UVs, then converts to the
/// free-screen V convention on the way out.
///
/// CONTEXT MENU: a Harmony postfix on Part.ShowContextMenu appends per-part
/// toggles to the flight right-click popup. The editor uses a different path
/// (DrawPartUi -> DrawPartInfo, DrawSubPartUi), so this is flight-only.
///
/// Parts are keyed on Part.InstanceId. Part.Id is the template id and repeats
/// across instances, so it cannot be used as a key.
internal static class McMonitorPart
{
    public const string TemplateId = "McMonitor";

    /// SubPart Id of the screen, from McMonitorAssets.xml.
    private const string ScreenSubPartId = "McMonitor_Screen";

    /// Point-light brightness for part screens. Deliberately much higher than
    /// the free-screen default (0.25) — a monitor is a lit panel in a cockpit,
    /// not a floating display. Seeds NEW proxies in SyncOne, and is the value
    /// Screen.ResetLight restores. Internal so McWorldScreen can read it.
    internal const float DefaultLightIntensity = 5f;

    // ================= keyed geometry cache =================

    /// CPU-side geometry for one screen mesh. Immutable once built.
    internal sealed class ScreenGeometry
    {
        public float3[] Pos = Array.Empty<float3>();
        public float2[] Uv = Array.Empty<float2>();
        public int[] Idx = Array.Empty<int>();
        public int AxA, AxB, Flat;
        public float3 Mn, Mx, Nrm;
    }

    private static readonly Dictionary<MeshReference, ScreenGeometry> _geom = new();
    private static bool _uvAttrTried;
    private static bool _uvAttrOk;
    private static MeshAttribute _uvAttr;

    public static string HitStatus { get; private set; } = "idle";

    internal static ScreenGeometry? GeometryFor(MeshReference? mesh)
        => mesh is not null && _geom.TryGetValue(mesh, out var g) ? g : null;

    /// The UV attribute's enum member name isn't in the decompiles, so resolve
    /// it once by name rather than guessing a literal that might not compile.
    private static bool ResolveUvAttribute()
    {
        if (_uvAttrTried) return _uvAttrOk;
        _uvAttrTried = true;
        foreach (string name in Enum.GetNames<MeshAttribute>())
        {
            if (name.Contains("UV", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Tex", StringComparison.OrdinalIgnoreCase))
            {
                _uvAttr = Enum.Parse<MeshAttribute>(name);
                _uvAttrOk = true;
                McLog.Line($"monitor: UV attribute = {name}");
                return true;
            }
        }
        HitStatus = "no UV attribute";
        McLog.Line("monitor: MeshAttribute has no UV/Tex member");
        return false;
    }

    private static ScreenGeometry? BuildGeometry(MeshReference mesh)
    {
        try
        {
            if (!ResolveUvAttribute()) return null;

            var pos = mesh.HostMesh.GetVertexSpan<float3>(MeshAttribute.Position);
            var uv = mesh.HostMesh.GetVertexSpan<float2>(_uvAttr);

            // IndexBuffer is nullable-typed; an interleaved mesh that renders
            // always has one, but guard rather than null-forgive.
            var idxBuf = mesh.HostMesh.IndexBuffer;
            if (idxBuf is null)
            {
                HitStatus = $"'{mesh.Id}': no index buffer";
                McLog.Line($"monitor: {HitStatus}");
                return null;
            }
            var idx = idxBuf.ToSpan<int>();

            if (pos.Length == 0 || uv.Length != pos.Length || idx.Length < 3)
            {
                HitStatus = $"'{mesh.Id}': bad mesh ({pos.Length}p {uv.Length}uv {idx.Length}i)";
                McLog.Line($"monitor: {HitStatus}");
                return null;
            }

            var g = new ScreenGeometry
            {
                Pos = pos.ToArray(),
                Uv = uv.ToArray(),
                Idx = idx.ToArray(),
            };

            // A flat quad has zero thickness on exactly one axis; that axis is
            // its normal, and the other two span the surface.
            float3 mn = new(float.MaxValue, float.MaxValue, float.MaxValue);
            float3 mx = new(float.MinValue, float.MinValue, float.MinValue);
            foreach (var p in g.Pos)
            {
                mn = new float3(MathF.Min(mn.X, p.X), MathF.Min(mn.Y, p.Y), MathF.Min(mn.Z, p.Z));
                mx = new float3(MathF.Max(mx.X, p.X), MathF.Max(mx.Y, p.Y), MathF.Max(mx.Z, p.Z));
            }
            float ex = mx.X - mn.X, ey = mx.Y - mn.Y, ez = mx.Z - mn.Z;
            int flat = ex <= ey && ex <= ez ? 0 : (ey <= ez ? 1 : 2);

            g.Flat = flat;
            g.AxA = (flat + 1) % 3;
            g.AxB = (flat + 2) % 3;
            g.Mn = mn;
            g.Mx = mx;

            // Authored normal, so the light sits in FRONT of the panel. The
            // geometric flat axis has no sign; the mesh normals do.
            float3 nsum = float3.Zero;
            foreach (var n in mesh.HostMesh.GetVertexSpan<float3>(MeshAttribute.Normal)) nsum += n;
            float nlen = MathF.Sqrt(float3.Dot(nsum, nsum));
            g.Nrm = nlen > 1e-6f ? nsum / nlen : AxisVec(flat);

            _geom[mesh] = g;
            HitStatus = $"{_geom.Count} mesh(es), last '{mesh.Id}' {g.Pos.Length}p {g.Idx.Length / 3}t flat={"XYZ"[flat]}";
            McLog.Line($"monitor: cached {HitStatus}");
            return g;
        }
        catch (Exception ex)
        {
            HitStatus = $"'{mesh.Id}': cache failed";
            McLog.Error("monitor geometry cache", ex);
            return null;
        }
    }

    /// Resolves the screen subpart, records its mesh on the proxy, and builds
    /// the cache entry if missing. Called from McWorldScreen.Tick so drawing
    /// and the light frame don't wait for the first hover. NOT gated on
    /// Screen.Enabled — the light frame needs the cache even when the screen
    /// is off.
    public static bool EnsureMeshCache(McWorldScreen.Screen s)
    {
        if (s.HostVehicle is not { } veh || veh.IsDisposed) return false;
        if (FindScreenSubPart(veh, s.PartInstanceId) is not { } screen) return false;

        var views = screen.Modules.Get<MeshViewModule>();
        if (views.IsEmpty) { HitStatus = "screen has no MeshView"; return false; }

        MeshReference mesh = views[0].MeshView;
        s.PartScreenMesh = mesh;
        return _geom.ContainsKey(mesh) || BuildGeometry(mesh) is not null;
    }

    private static float Comp(float3 v, int axis) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };

    private static float3 AxisVec(int axis) => axis switch
    {
        0 => new float3(1f, 0f, 0f),
        1 => new float3(0f, 1f, 0f),
        _ => new float3(0f, 0f, 1f),
    };

    /// Barycentric UV of a local-space hit, in the mesh's own glTF convention
    /// (v = 0 at the image top). Exact for any UV layout, so it survives a
    /// Blender re-orientation without touching this code.
    private static bool TryUvAt(ScreenGeometry g, float3 local, out float u, out float v)
    {
        u = v = 0f;
        float px = Comp(local, g.AxA), py = Comp(local, g.AxB);

        for (int i = 0; i + 2 < g.Idx.Length; i += 3)
        {
            int i0 = g.Idx[i], i1 = g.Idx[i + 1], i2 = g.Idx[i + 2];
            float x0 = Comp(g.Pos[i0], g.AxA), y0 = Comp(g.Pos[i0], g.AxB);
            float x1 = Comp(g.Pos[i1], g.AxA), y1 = Comp(g.Pos[i1], g.AxB);
            float x2 = Comp(g.Pos[i2], g.AxA), y2 = Comp(g.Pos[i2], g.AxB);

            float d = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2);
            if (MathF.Abs(d) < 1e-12f) continue;

            float w0 = ((y1 - y2) * (px - x2) + (x2 - x1) * (py - y2)) / d;
            float w1 = ((y2 - y0) * (px - x2) + (x0 - x2) * (py - y2)) / d;
            float w2 = 1f - w0 - w1;

            const float eps = -1e-4f;
            if (w0 < eps || w1 < eps || w2 < eps) continue;

            u = w0 * g.Uv[i0].X + w1 * g.Uv[i1].X + w2 * g.Uv[i2].X;
            v = w0 * g.Uv[i0].Y + w1 * g.Uv[i1].Y + w2 * g.Uv[i2].Y;
            return u >= 0f && u <= 1f && v >= 0f && v <= 1f;
        }
        return false;
    }

    /// Geometry caches hold no GPU resources — McWorldScreen owns those — so
    /// this only drops CPU arrays. Safe to call at any time.
    public static void ClearGeometry()
    {
        _geom.Clear();
        HitStatus = "idle";
    }

    // ================= transforms =================

    /// Ego matrix of the screen subpart — the model for our unlit draw.
    public static bool TryGetScreenEgo(McWorldScreen.Screen s, Camera cam, out float4x4 ego)
    {
        ego = float4x4.Identity;
        if (s.HostVehicle is not { } veh || veh.IsDisposed) return false;
        if (FindScreenSubPart(veh, s.PartInstanceId) is not { } screen) return false;

        double4x4 vehMat = veh.GetMatrixAsmb2Ego(cam);
        double4x4 m = screen.MatrixAsmb2Ego(ref vehMat);
        ego = float4x4.Pack(in m);
        return true;
    }

    /// Centre, facing normal and world-space span of the part's screen, for the
    /// point light. Span is measured through the matrix so a scaled part gets a
    /// correctly sized light.
    public static bool TryGetScreenFrame(McWorldScreen.Screen s, Camera cam,
                                         out float3 centreEgo, out float3 normalEgo, out float span)
    {
        centreEgo = normalEgo = float3.Zero; span = 0f;
        if (GeometryFor(s.PartScreenMesh) is not { } g) return false;
        if (!TryGetScreenEgo(s, cam, out float4x4 f)) return false;

        try
        {
            centreEgo = float3.Transform((g.Mn + g.Mx) * 0.5f, f);

            float3 n = float4.Transform(new float4(g.Nrm, 0f), f).XYZ;
            float nl = MathF.Sqrt(float3.Dot(n, n));
            if (nl < 1e-9f) return false;
            normalEgo = n / nl;

            float3 ext = g.Mx - g.Mn;
            float3 wa = float4.Transform(new float4(AxisVec(g.AxA) * Comp(ext, g.AxA), 0f), f).XYZ;
            float3 wb = float4.Transform(new float4(AxisVec(g.AxB) * Comp(ext, g.AxB), 0f), f).XYZ;
            span = MathF.Max(MathF.Sqrt(float3.Dot(wa, wa)), MathF.Sqrt(float3.Dot(wb, wb)));
            return span > 1e-5f;
        }
        catch (Exception ex)
        {
            McLog.Error("monitor screen frame", ex);
            return false;
        }
    }

    // ================= hit testing =================

    /// Called from McWorldScreen.TickInteraction with the ego-space ray
    /// direction. The camera is the ego origin, so the ray starts at zero.
    /// Returns UV in the FREE-SCREEN convention (v = 1 at top), matching what
    /// TickInteraction's cursor formula and McPanelTexture.HitButton expect.
    public static bool TryHitProxy(McWorldScreen.Screen s, float3 dirEgo,
                                   out float u, out float v, out float t)
    {
        u = v = 0f; t = 0f;
        if (s.HostVehicle is not { } veh || veh.IsDisposed) return false;
        if (FindScreenSubPart(veh, s.PartInstanceId) is not { } screen) return false;

        var views = screen.Modules.Get<MeshViewModule>();
        if (views.IsEmpty) { HitStatus = "screen has no MeshView"; return false; }

        MeshReference mesh = views[0].MeshView;
        if (!_geom.TryGetValue(mesh, out var g))
        {
            if (BuildGeometry(mesh) is not { } built) return false;
            g = built;
        }
        s.PartScreenMesh = mesh;

        try
        {
            double4x4 vehMat = veh.GetMatrixAsmb2Ego(Program.GetCamera());

            // float3 and double3 have no cast operator between them; float
            // widens to double implicitly in the constructor.
            var ray = new Ray
            {
                Origin = double3.Zero,
                Direction = new double3(dirEgo.X, dirEgo.Y, dirEgo.Z),
            };

            if (!screen.RayCastEgoSubPart(ref vehMat, ray,
                    out double near, out _, out double3 hitAsmb, out _, out _, out _))
                return false;

            // nearIntersectionPositionAsmb is in the subpart's own assembly
            // frame — the same frame as the raw mesh vertices.
            if (!TryUvAt(g, float3.Pack(in hitAsmb), out float meshU, out float meshV))
                return false;

            // glTF UVs are v=0 at top; the free-screen path uses v=1 at top.
            // Without this the cursor lands vertically mirrored.
            u = meshU;
            v = 1f - meshV;
            t = (float)near;
            return true;
        }
        catch (Exception ex)
        {
            HitStatus = "raycast failed";
            McLog.Error("monitor pick raycast", ex);
            return false;
        }
    }

    private static Part? FindScreenSubPart(Vehicle veh, uint partInstanceId)
    {
        foreach (Part p in veh.Parts.Parts)
        {
            if (p.InstanceId != partInstanceId) continue;
            foreach (Part sub in p.SubParts)
                if (sub.Template.Id == ScreenSubPartId) return sub;
            return null;
        }
        return null;
    }

    // ================= flight context menu =================

    private const string MenuHarmonyId = "MinecraftKSA.PartMenu";
    private static Harmony? _menuHarmony;

    /// Part.OnDrawUi calls ShowContextMenu while the popup is still open, with
    /// ConsoleStyle.PushWidgetStyle already applied and EndPopup still to come,
    /// so a postfix lands inside the open popup and inherits the console
    /// styling. ShowContextMenu is public virtual with a single overload, and
    /// Part is never subclassed by KSA, so patching the body covers every call.
    public static void InstallMenu()
    {
        try
        {
            var target = typeof(Part).GetMethod(nameof(Part.ShowContextMenu),
                BindingFlags.Instance | BindingFlags.Public);
            var post = typeof(McMonitorPart).GetMethod(nameof(ContextMenuPostfix),
                BindingFlags.Static | BindingFlags.Public);

            if (target is null || post is null)
            {
                McLog.Line("Part.ShowContextMenu not found; part menu items disabled");
                return;
            }

            _menuHarmony = new Harmony(MenuHarmonyId);
            _menuHarmony.Patch(target, postfix: new HarmonyMethod(post));
            McLog.Line("part menu hook installed (Part.ShowContextMenu)");
        }
        catch (Exception ex) { McLog.Error("part menu install", ex); }
    }

    public static void UninstallMenu()
    {
        try { _menuHarmony?.UnpatchAll(MenuHarmonyId); } catch { }
        _menuHarmony = null;
    }

    /// Harmony postfix. __result is read-only here: we deliberately leave the
    /// popup open so all toggles can be flipped in one visit.
    public static void ContextMenuPostfix(Part __instance, bool __result)
    {
        if (__result) return;                                   // something already activated
        if (__instance.Template.Id != TemplateId) return;

        var s = Find(McWorldScreen.Instances, __instance.InstanceId);
        if (s is null)
        {
            // SyncAll is throttled, so the proxy can lag a few frames behind a
            // freshly placed part.
            ImGui.SeparatorText((ImString)"Minecraft");
            ImGui.Text((ImString)"initialising...");
            return;
        }

        ImGui.SeparatorText((ImString)"Minecraft");

        // Screen: texture + interaction. Disabling releases capture and hover
        // first, otherwise the mouse would stay owned by a dead panel.
        if (ImGui.MenuItem((ImString)"Screen enabled", (ImString)string.Empty, s.Enabled))
        {
            s.Enabled = !s.Enabled;
            if (!s.Enabled) McWorldScreen.OnScreenRemoved(s);
        }

        // Capture: whether clicking locks the mouse into first-person control.
        // Off keeps the screen interactive — cursor, GUI clicks, keys — but it
        // never engages, and never auto-resumes.
        if (ImGui.MenuItem((ImString)"Capture allowed", (ImString)string.Empty, s.CaptureAllowed))
            s.CaptureAllowed = !s.CaptureAllowed;

        // Light: independent of the screen. Intensity is untouched here; it's
        // the slider's job.
        if (ImGui.MenuItem((ImString)"Light enabled", (ImString)string.Empty, s.LightOn))
            s.LightOn = !s.LightOn;
    }

    // ================= bindless screen texture (dormant) =================

    private const string TextureId = "McScreenPlaceholder";

    private static bool _texResolved;
    private static int _texHandle = -1;
    private static VkImageView _texOriginal;
    private static VkImageView _texBound;

    private static McTexture? _partTex;
    private static McTexture? _plateTex;
    private static McTexture? _hoverTex;

    /// False: we draw the screen ourselves. Set true AND restore
    /// PartModelDynamic on the screen subpart to go back to engine rendering.
    public static bool BindlessScreen = false;

    public static bool TextureEnabled = true;
    public static string TextureStatus { get; private set; } = "off (own draw)";

    private static void ResolveTexture()
    {
        if (_texResolved) return;
        _texResolved = true;
        try
        {
            var tex = ModLibrary.Get<TextureReference>(TextureId);

            // BindlessHandle defaults to 0, and slot 0 is the library's own
            // empty texture. Repointing before the asset binds would make every
            // unbound material slot in the game show our image.
            if (!tex.IsBound)
            {
                _texResolved = false;
                TextureStatus = "not bound yet";
                return;
            }

            _texHandle = tex.BindlessHandle;
            _texOriginal = tex.ImageView;
            TextureStatus = $"handle {_texHandle}";
            McLog.Line($"monitor screen: '{TextureId}' handle={_texHandle}");
        }
        catch (Exception ex)
        {
            _texHandle = -1;
            TextureStatus = "resolve failed";
            McLog.Line($"monitor screen: resolve failed ({ex.Message})");
        }
    }

    private static void Bind(VkImageView view, string what)
    {
        if (_texHandle < 0 || view.IsNull()) return;
        if (_texBound.Equals(view)) return;

        try
        {
            Program.Instance.BindlessTextures.SetTexture(
                _texHandle, view, VkImageLayout.ShaderReadOnlyOptimal);
            _texBound = view;
            TextureStatus = $"{what} (handle {_texHandle})";
        }
        catch (Exception ex)
        {
            TextureStatus = "publish failed";
            McLog.Error("monitor screen publish", ex);
            TextureEnabled = false;
        }
    }

    public static void Tick()
    {
        if (!BindlessScreen) return;
        if (!TextureEnabled || McDebug.ShuttingDown) return;

        ResolveTexture();
        if (_texHandle < 0) return;

        bool playing = McDebug.Texture && McWorldScreen.Game is { Ready: true, Quit: false };
        if (playing) return;

        if (Program.Editor is not null) { ShowPlaceholder(); return; }

        bool anyHovered = false;
        foreach (var s in McWorldScreen.Instances)
            if (s.HitOnly && s.Hovered) { anyHovered = true; break; }

        if (anyHovered)
            ShowPlate(_hoverTex ??= new McTexture(), McPanelTexture.Hover, "plate hover");
        else
            ShowPlate(_plateTex ??= new McTexture(), McPanelTexture.Normal, "plate");
    }

    private static void ShowPlate(McTexture tex, byte[] pixels, string what)
    {
        if (!tex.Valid)
            tex.Upload(pixels, McPanelTexture.Width, McPanelTexture.Height, flipRows: true);
        if (tex.Valid) Bind(tex.View, what);
    }

    private static void ShowPlaceholder()
    {
        if (!_texOriginal.IsNull()) Bind(_texOriginal, "placeholder");
    }

    public static void PublishFrame(byte[] rgba, int w, int h)
    {
        if (!BindlessScreen) return;
        if (!TextureEnabled || McDebug.ShuttingDown) return;

        ResolveTexture();
        if (_texHandle < 0) return;

        _partTex ??= new McTexture();
        _partTex.Upload(rgba, w, h, flipRows: true);
        if (_partTex.Valid) Bind(_partTex.View, "live");
    }

    public static void RestoreTexture()
    {
        if (!BindlessScreen) return;
        if (_texHandle < 0 || _texBound.IsNull()) return;
        _texBound = default;
        if (McDebug.ShuttingDown) return;
        ShowPlaceholder();
    }

    public static void ResetTexture()
    {
        RestoreTexture();
        _partTex?.Dispose(); _partTex = null;
        _plateTex?.Dispose(); _plateTex = null;
        _hoverTex?.Dispose(); _hoverTex = null;
        _texResolved = false;
        _texHandle = -1;
        _texOriginal = default;
        TextureStatus = BindlessScreen ? "idle" : "off (own draw)";
    }

    // ================= hit-only proxies =================

    public static bool FollowParts = true;

    /// Parts only change in the editor, so a light throttle is plenty.
    public static int SyncEveryFrames = 6;
    private static int _tick;

    public static void SyncAll()
    {
        var list = McWorldScreen.Instances;

        // Free screens created before a vessel was controlled adopt one now.
        Vehicle? controlled = Program.ControlledVehicle;
        foreach (var s in list)
            if (!s.FromPart && s.HostVehicle is null && controlled is not null and not KittenEva)
                s.HostVehicle = controlled;

        if (!FollowParts)
        {
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].FromPart) RemoveAt(list, i);
            DropDead(list);
            return;
        }

        if ((_tick++ % System.Math.Max(1, SyncEveryFrames)) != 0) { DropDead(list); return; }

        // CurrentSystem is null before a system is instantiated. Guard BEFORE
        // clearing Seen, or every proxy would be marked unseen and then dropped
        // by the sweep below.
        if (Universe.CurrentSystem is not { } system) { DropDead(list); return; }

        foreach (var s in list)
            if (s.FromPart) s.Seen = false;

        foreach (Astronomical a in system.All.AsSpan())
        {
            if (a is not Vehicle v) continue;
            if (v.IsDisposed) continue;
            if (v is KittenEva) continue;          // no monitors on an EVA suit
            SyncOne(v);
        }

        for (int i = list.Count - 1; i >= 0; i--)
        {
            var s = list[i];
            if (s.FromPart && !s.Seen) RemoveAt(list, i);
        }
        DropDead(list);
    }

    private static void SyncOne(Vehicle veh)
    {
        var list = McWorldScreen.Instances;
        foreach (Part p in veh.Parts.Parts)
        {
            if (p.Template.Id != TemplateId) continue;

            var s = Find(list, p.InstanceId);
            if (s is null)
            {
                // No width/height/offset: the part's own mesh is the surface,
                // and both distance and the light frame come from the real
                // geometry rather than a quad model.
                s = new McWorldScreen.Screen
                {
                    Name = $"Monitor {p.InstanceId}",
                    FromPart = true,
                    HitOnly = true,
                    HostVehicle = veh,
                    PartInstanceId = p.InstanceId,
                    Anchor = McWorldScreen.AnchorMode.Part,
                    LightIntensity = DefaultLightIntensity,
                    LightOn = true,
                    CaptureAllowed = true,
                };
                list.Add(s);
                McLog.Line($"monitor part {p.InstanceId} on '{veh.Id}' -> proxy");
            }
            s.HostVehicle = veh;
            s.Seen = true;
        }
    }

    private static void DropDead(List<McWorldScreen.Screen> list)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var s = list[i];
            if (s.HostVehicle is null || s.HostVehicle.IsDisposed || s.HostVehicle is KittenEva)
                RemoveAt(list, i);
        }
    }

    private static McWorldScreen.Screen? Find(List<McWorldScreen.Screen> list, uint instanceId)
    {
        foreach (var s in list)
            if (s.FromPart && s.PartInstanceId == instanceId) return s;
        return null;
    }

    private static void RemoveAt(List<McWorldScreen.Screen> list, int i)
    {
        McWorldScreen.OnScreenRemoved(list[i]);
        list.RemoveAt(i);
        if (McWorldScreen.SelectedIndex >= list.Count)
            McWorldScreen.SelectedIndex = list.Count - 1;
        if (McWorldScreen.SelectedIndex < 0) McWorldScreen.SelectedIndex = 0;
    }
}