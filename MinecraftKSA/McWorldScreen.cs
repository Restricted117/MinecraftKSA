using System.Reflection;
using Brutal;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using RenderCore;
using RenderCore.Systems;

namespace MinecraftKSA;

/// Many world-space panels across many vessels, one Minecraft instance.
///
/// Two kinds of instance, both drawn by the same unlit technique:
///   - free screens: a unit quad with runtime curvature
///   - monitor parts: the part's own screen geometry, keyed per MeshReference
///     so variants sharing a mesh share a buffer. Drawn 2 mm proud of the
///     engine's placeholder, which is what shows in the editor.
///
/// Split across two hooks. Tick() carries everything that must keep running
/// with KSA's UI hidden — part sync, mesh builds AND interaction. OnGui()
/// carries only the settings window, which needs an open ImGui frame.
///
/// Interaction can live in the tick because Program.PrepareImGui runs
/// unconditionally, before the DrawUI gates, so ImGui IO is fed from GLFW even
/// when no windows are drawn.
///
/// Anchoring is by Part.InstanceId, never Part.Id — the latter is the template
/// id and repeats across instances of the same part.
///
/// Curvature: Y bends across the width, X across the height, Both is a spherical
/// cap. Picking is analytic: ray-cylinder for Y/X, ray-sphere for Both.
///
/// Render: postfix on SuperMeshRenderSystem.RenderTranslucencyPass.
/// Light:  postfix on Vehicle.OnPreRender — fires per vessel.
internal static unsafe class McWorldScreen
{
    public enum AnchorMode { Billboard, Part }

    /// Which axis the panel bends about. Y matches the original horizontal curve.
    public enum BendAxis { Y, X, Both }

    public sealed class Screen
    {
        private static int _nextId = 1;
        public readonly int Id = _nextId++;

        public string Name = "Screen";
        public bool Enabled = true;
        public AnchorMode Anchor = AnchorMode.Part;

        /// Pinned at creation. Never re-pointed at the controlled vessel.
        public Vehicle? HostVehicle;

        public bool FromPart;
        public uint PartInstanceId;
        public bool Seen;

        /// Monitor-part proxy: the surface is the part's own screen mesh, so
        /// picking, the light frame and the draw all come from it rather than
        /// from a quad built out of WidthMeters/OffsetY.
        public bool HitOnly;

        /// Resolved screen mesh for a proxy. Key into the geometry and GPU
        /// buffer caches, so variants sharing a mesh share both.
        public MeshReference? PartScreenMesh;

        /// Anchor target for free screens. 0 = auto (first non-subpart).
        public uint AnchorInstanceId;

        public float WidthMeters = 2.0f;
        public float HeightMeters = 1.125f;
        public float OffsetX = 0.0f;
        public float OffsetY = 3.0f;
        public float OffsetZ = 0.0f;
        public float RotXDeg = 0.0f;
        public float RotYDeg = 0.0f;
        public float RotZDeg = 0.0f;

        /// Free-screen default. Part proxies override this in
        /// McMonitorPart.SyncOne.
        public float LightIntensity = 0.25f;

        /// Independent of Enabled: a dark panel can still illuminate, and a lit
        /// panel can have its light off.
        public bool LightOn = true;

        /// Whether clicking can lock the mouse into first-person control. When
        /// false the screen stays interactive — cursor, GUI clicks, keys — but
        /// never engages capture, and never auto-resumes either.
        public bool CaptureAllowed = true;

        /// Arc angle in degrees. 0 = flat. The bent dimension is the ARC length.
        public int CurvatureDeg = 0;
        /// true = centre bulges toward the viewer; false = edges do.
        public bool Convex = false;
        public BendAxis Bend = BendAxis.Y;

        /// Which Mk1 pod the IVA presets target. 0 = first.
        public uint IvaPodInstanceId;

        public bool Hovered;
        public float HitT, U, V;
        public float DistanceM;

        public Screen Clone() => new Screen
        {
            Name = Name + " copy",
            Enabled = Enabled,
            Anchor = Anchor,
            HostVehicle = HostVehicle,
            AnchorInstanceId = AnchorInstanceId,
            HitOnly = HitOnly,
            PartScreenMesh = PartScreenMesh,
            WidthMeters = WidthMeters,
            HeightMeters = HeightMeters,
            OffsetX = OffsetX,
            OffsetY = OffsetY + 0.25f,
            OffsetZ = OffsetZ,
            RotXDeg = RotXDeg,
            RotYDeg = RotYDeg,
            RotZDeg = RotZDeg,
            LightIntensity = LightIntensity,
            LightOn = LightOn,
            CaptureAllowed = CaptureAllowed,
            CurvatureDeg = CurvatureDeg,
            Convex = Convex,
            Bend = Bend,
            IvaPodInstanceId = IvaPodInstanceId,
        };
    }

    public static readonly List<Screen> Instances = new();
    public static int SelectedIndex;

    public static Screen? Selected =>
        SelectedIndex >= 0 && SelectedIndex < Instances.Count ? Instances[SelectedIndex] : null;

    public static void OnScreenRemoved(Screen s)
    {
        if (_captured == s) Release();
        if (_hovered == s) _hovered = null;
        if (_pendingCapture == s) _pendingCapture = null;
        if (_resumeOnGrab == s) _resumeOnGrab = null;
    }

    // ================= global settings =================

    public static bool Interactive = true;
    public static bool HideSubParts = true;
    public static bool SettingsOpen = false;
    public static double LookSensitivity = 1.0;

    /// Multiplier on every placement field's drag speed.
    public static float InputSensitivity = 2.0f;

    /// Beyond this camera distance the panel stops drawing / interacting.
    public static float MaxRenderDistanceM = 1000f;

    public static bool LightEnabled = true;
    public static int LightSampleEvery = 6;
    public static int LightSampleStride = 8;
    public static float LightSmoothing = 0.15f;

    public static McGameThread? Game;

    /// Set by the mod: a plate's Play button calls this.
    public static Action? RequestPlay;

    /// Set by the mod: display-mode switch, driven from the settings window.
    public static Action<McDisplayMode>? RequestDisplay;

    // Resolution belongs to the single Minecraft instance, not to a screen.
    private static int _pendingW, _pendingH;
    private static bool _pendingInit;

    public static bool Captured => _captured is not null;

    /// True while the cursor is over any panel. The mod's input prefixes use
    /// this so KSA's own PartPicking doesn't consume a click meant for us.
    public static bool Hovering => _hovered is not null;

    public static string Status { get; private set; } = "idle";

    /// Read-outs for the debug window.
    public static string RayDebug => _rayDebug;
    public static string LightDebug => _lightDebug;
    public static string ModeText =>
        WorldOn ? (Playing ? "World - playing" : "World - plates") : "Window";

    // ================= texture bridge =================

    private static VkImageView _textureView;
    private static int _texW = 854, _texH = 480;

    public static void Publish(VkImageView view, int w, int h, byte[]? pixels = null)
    {
        _textureView = view;
        _texW = Math.Max(1, w);
        _texH = Math.Max(1, h);
        if (pixels is not null) SampleAverage(pixels, _texW, _texH);
    }

    public static void ClearTexture() => _textureView = default;

    private static bool WorldOn => McDebug.Display == McDisplayMode.World;

    private static bool Playing =>
        McDebug.Texture && Game is { Ready: true, Quit: false } && !_textureView.IsNull();

    // ================= state =================

    private static Screen? _captured, _hovered;
    private static bool _cursorOwned, _haveLastCursor, _loggedHit;
    private static double2 _lastCursor;
    private static string _rayDebug = "";
    private static string _lightDebug = "light: idle";
    private static float2 _rayNdc;

    /// True while we are actually forwarding input to the game.
    private static bool _forwarding;

    /// Physical Escape state, so it can be forwarded on edges only. ImGui's
    /// IsKeyPressed defaults to repeat = true, and Escape toggles the pause
    /// menu — repeating it flaps the menu while the key is held.
    private static bool _escDown;

    /// Armed by a Play-plate click, consumed once the game is actually grabbed.
    /// Engaging immediately doesn't work: Playing is still false (no frame
    /// uploaded yet) and the !Playing branch calls Release() every frame.
    private static Screen? _pendingCapture;
    private static int _pendingCaptureFrames;

    /// Counted only while Playing, so level generation doesn't eat it. Covers
    /// the case where the game opens in a menu instead of grabbed.
    private const int PendingCaptureWindow = 180;

    /// Panel to re-capture when the game re-grabs. Set when a release was
    /// caused by the pause menu opening, and re-armed by a click on the panel
    /// while a menu is up. No frame budget — browsing options can take a while.
    private static Screen? _resumeOnGrab;

    /// One-shot: forces the Screens tab on the spawner's first frame, after
    /// which ImGui's own tab memory takes over.
    private static bool _tabsInitialised;

    /// Hover read-out on the screen list. #39FF14 for the text, and a low-alpha
    /// wash of the same hue behind the whole row so it reads as one green band
    /// without the label losing contrast against its own background.
    private static readonly float4 NeonGreen = new float4(0.224f, 1f, 0.078f, 1f);
    private static readonly float4 NeonRowWash = new float4(0.224f, 1f, 0.078f, 0.20f);

    // Button palettes. Additive actions are green, destructive / reset actions
    // are red, so intent reads before the label does. Text is forced near-white
    // on both so the label stays legible against the saturated fill.
    private static readonly float4 GreenIdle = new float4(0.145f, 0.560f, 0.255f, 1f);
    private static readonly float4 GreenHover = new float4(0.190f, 0.700f, 0.320f, 1f);
    private static readonly float4 GreenActive = new float4(0.110f, 0.450f, 0.200f, 1f);

    private static readonly float4 RedIdle = new float4(0.640f, 0.145f, 0.145f, 1f);
    private static readonly float4 RedHover = new float4(0.800f, 0.200f, 0.180f, 1f);
    private static readonly float4 RedActive = new float4(0.510f, 0.105f, 0.105f, 1f);

    private static readonly float4 ButtonLabel = new float4(0.98f, 0.98f, 0.98f, 1f);

    private static McTexture? _plateNormal, _plateHover;

    private const string HarmonyId = "MinecraftKSA.WorldScreen";
    private static Harmony? _harmony;
    private static ScreenRenderer? _renderer;
    private static bool _subscribed;

    // ================= input state reconciliation =================

    /// Minecraft keeps its own key-down and button-down state. We stop
    /// forwarding on uncapture / hover loss, so anything held at that moment
    /// would never get its release and would stay down until physically
    /// pressed again. Releases for keys that aren't down are harmless no-ops.
    private static void ClearAllInput()
    {
        if (McDebug.ShuttingDown) return;
        if (Game is not { } g || g.Quit) return;

        foreach (var (_, glfwKey) in McKeyMap.Pairs)
            g.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
        for (int b = 0; b < 3; b++)
            g.Enqueue(new McInput(McInput.Button, b, McNative.GLFW_RELEASE));
    }

    /// Clear, then re-send every key that is physically down right now.
    /// Clearing alone on capture would break a held key: we'd send its release
    /// and ImGui.IsKeyPressed would never re-fire, so it would stay up until
    /// re-pressed.
    ///
    /// Escape is deliberately excluded. It's a toggle in Minecraft, and the
    /// keypress that closed the pause menu is usually still held when the
    /// resume fires — replaying it immediately re-opened the menu.
    /// Mouse buttons are excluded too: the engaging click enqueues its own.
    private static void ResyncInput()
    {
        ClearAllInput();
        if (McDebug.ShuttingDown) return;
        if (Game is not { } g || g.Quit) return;

        foreach (var (imKey, glfwKey) in McKeyMap.Pairs)
        {
            if (imKey == ImGuiKey.Escape) continue;
            if (ImGui.IsKeyDown(imKey))
                g.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
        }
    }

    /// Idempotent: only fires on the forwarding -> not-forwarding transition.
    private static void StopForwarding()
    {
        if (!_forwarding) return;
        _forwarding = false;
        ClearAllInput();
    }

    // ================= host validity =================

    /// A vehicle can be alive while its part tree has been swapped or disposed
    /// (VehicleEditor.Dispose reassigns ExistingVehicle.Parts). Reading parts
    /// off a disposed tree is undefined, so check both.
    private static bool HostAlive(Screen s, out Vehicle veh)
    {
        veh = s.HostVehicle!;
        if (veh is null || veh.IsDisposed) return false;
        if (veh is KittenEva) return false;
        var tree = veh.Parts;
        return tree is not null && !tree.IsDisposed;
    }

    /// Disambiguates instances of the same template. KSA's own part menus use
    /// the same DisplayName + InstanceId pairing.
    private static string PartLabel(Part p) => $"{p.DisplayName} #{p.InstanceId}";

    /// io.WantCaptureMouse is unusable as our own gate: we force it true via
    /// SetNextFrameWantCaptureMouse, ImGui consumes that in NewFrame and resets
    /// it, so it reads true on exactly the following frame. Gating on it made
    /// every other frame dead — dropping presses AND releases, which is why
    /// buttons needed two or three clicks. Test real UI state instead.
    ///
    /// With KSA's UI hidden nothing can own the mouse, and we're running after
    /// ImGui.Render() has closed the frame, so skip the hover query entirely.
    private static bool UiOwnsMouse()
    {
        if (!Program.DrawUI) return false;
        return ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow | ImGuiHoveredFlags.ChildWindows)
               || ImGui.IsAnyItemActive();
    }

    // ================= IVA screen presets =================

    /// Template id of the Mk1 command pod. UPDATE to the real id — the label
    /// under the preset buttons shows what actually matched.
    private const string Mk1PodTemplateId = "CoreCommandA_Prefab_Mk1";

    /// Measured IVA transforms. X/Y/Z and W/H are metres, Rx/Ry/Rz degrees.
    /// Brightness is the point-light scalar. When CurvatureDeg is non-zero, W
    /// (or H for an X bend) becomes the ARC length.
    private readonly struct IvaPreset
    {
        public readonly float X, Y, Z, Rx, Ry, Rz, W, H, Brightness;
        public readonly int CurvatureDeg;
        public readonly bool Convex;
        public readonly BendAxis Bend;

        public IvaPreset(float x, float y, float z, float rx, float ry, float rz,
                         float w, float h,
                         float bright = 0.25f, int curve = 0, bool convex = false,
                         BendAxis axis = BendAxis.Y)
        {
            X = x; Y = y; Z = z;
            Rx = rx; Ry = ry; Rz = rz;
            W = w; H = h;
            Brightness = bright;
            CurvatureDeg = curve;
            Convex = convex;
            Bend = axis;
        }
    }

    private static readonly IvaPreset IvaLeft = new(
        x: 0.126f, y: -0.43f, z: -0.19f, rx: -90f, ry: 0.0f, rz: 75.0f,
        w: 0.35f, h: 0.25f,
        bright: 0.25f, curve: 0, convex: false, axis: BendAxis.Y);

    private static readonly IvaPreset IvaRight = new(
        x: 0.14f, y: 0.429f, z: -0.19f, rx: 90f, ry: 180f, rz: -75f,
        w: 0.35f, h: 0.25f,
        bright: 0.25f, curve: 0, convex: false, axis: BendAxis.Y);

    private static readonly IvaPreset IvaCenter = new(
        x: 0.156f, y: 0.0f, z: -0.295f, rx: -90f, ry: 0.0f, rz: 90f,
        w: 0.48f, h: 0.34f,
        bright: 0.25f, curve: 0, convex: false, axis: BendAxis.Y);

    private static readonly IvaPreset IvaCenterUltraWideCurved = new(
        x: 0.156f, y: 0.0f, z: -0.295f, rx: -90f, ry: 0.0f, rz: 90f,
        w: 1.0f, h: 0.34f,
        bright: 0.25f, curve: 60, convex: false, axis: BendAxis.Y);

    /// Reused each draw so the settings window doesn't allocate per frame.
    private static readonly List<Part> _pods = new();

    private static void ApplyIva(Screen s, Part pod, in IvaPreset p)
    {
        s.Anchor = AnchorMode.Part;
        s.AnchorInstanceId = pod.InstanceId;   // not pod.Id — that's the template
        s.OffsetX = p.X; s.OffsetY = p.Y; s.OffsetZ = p.Z;
        s.RotXDeg = p.Rx; s.RotYDeg = p.Ry; s.RotZDeg = p.Rz;
        s.WidthMeters = p.W;
        s.HeightMeters = p.H;
        s.LightIntensity = p.Brightness;
        s.Bend = p.Bend;
        s.Convex = p.Convex;
        // Both mode folds past ~127 deg; clamp so a preset can't exceed it.
        s.CurvatureDeg = Math.Clamp(p.CurvatureDeg, 0, MaxArcFor(p.Bend));
    }

    private static bool HasToken(Part p, string token)
        => p.Template.Id.Contains(token, StringComparison.OrdinalIgnoreCase)
        || (p.DisplayName?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false);

    /// Exact template id first; the loose fallback only runs if none matched.
    private static void CollectMk1Pods(Vehicle? veh)
    {
        _pods.Clear();
        if (veh is null || veh.IsDisposed) return;
        var tree = veh.Parts;
        if (tree is null || tree.IsDisposed) return;

        foreach (Part p in tree.Parts)
            if (string.Equals(p.Template.Id, Mk1PodTemplateId, StringComparison.OrdinalIgnoreCase))
                _pods.Add(p);

        if (_pods.Count > 0) return;

        foreach (Part p in tree.Parts)
        {
            if (!HasToken(p, "Mk1") && !HasToken(p, "Mk 1")) continue;
            if (HasToken(p, "Command") || HasToken(p, "Capsule") || HasToken(p, "Pod"))
                _pods.Add(p);
        }
    }

    /// Stored InstanceId -> current index. Falls back to the first pod if the
    /// remembered one is gone; the id is kept so an undo restores the choice.
    private static int ResolvePodIndex(Screen s)
    {
        if (s.IvaPodInstanceId == 0) return 0;
        for (int i = 0; i < _pods.Count; i++)
            if (_pods[i].InstanceId == s.IvaPodInstanceId) return i;
        return 0;
    }

    // ================= mesh buffers =================

    /// Both mode reaches the corner at theta/sqrt(2). Past ~127 deg that
    /// exceeds a hemisphere and the cap folds back on itself.
    private const int MaxArcBoth = 120;
    private const int MaxArcSingle = 180;

    private static int MaxArcFor(BendAxis axis) => axis == BendAxis.Both ? MaxArcBoth : MaxArcSingle;

    private sealed class CurvedMesh
    {
        // BufferEx is a struct; default is fine because the builders assign
        // both before the mesh is ever used.
        public BufferEx Pos;
        public BufferEx Uv;
        public int Verts;
        public void Dispose() { Pos.Dispose(); Uv.Dispose(); }
    }

    private static readonly Dictionary<(int Deg, bool Convex, BendAxis Axis), CurvedMesh> _meshes = new();

    /// One entry per distinct screen mesh. Variants sharing a mesh share a
    /// buffer; variants with different meshes each get their own.
    private static readonly Dictionary<MeshReference, CurvedMesh> _partMeshes = new();

    /// s and t are both in [-0.5, 0.5]. Along either centre line, Both reduces
    /// exactly to the cylindrical curve, so arc length is preserved per axis.
    private static float3 CurvePoint(float s, float t, float theta, float r,
                                     float sigma, float zOff, BendAxis axis)
    {
        float u = s * theta, v = t * theta;

        if (axis == BendAxis.X)
            return new float3(s, r * MathF.Sin(v), sigma * r * (1f - MathF.Cos(v)) + zOff);

        if (axis == BendAxis.Both)
        {
            float a = MathF.Sqrt(u * u + v * v);
            if (a < 1e-6f) return new float3(0f, 0f, zOff);
            float sa = MathF.Sin(a);
            return new float3(r * sa * (u / a),
                              r * sa * (v / a),
                              sigma * r * (1f - MathF.Cos(a)) + zOff);
        }

        return new float3(r * MathF.Sin(u), t, sigma * r * (1f - MathF.Cos(u)) + zOff);
    }

    private static void CurveParams(int deg, bool convex, BendAxis axis,
                                    out float theta, out float r, out float sigma, out float zOff)
    {
        theta = deg * (MathF.PI / 180f);
        r = 1f / theta;                       // unit arc length
        sigma = convex ? -1f : 1f;

        // Deepest point: the edge for a single axis, the corner for Both.
        float maxAngle = axis == BendAxis.Both ? theta * 0.70710678f : theta * 0.5f;
        float sag = r * (1f - MathF.Cos(maxAngle));
        // Convex edges would sink behind the mount plane; lift the whole arc.
        zOff = convex ? sag : 0f;
    }

    private static CurvedMesh BuildCurved(int deg, bool convex, BendAxis axis, Renderer r)
    {
        CurveParams(deg, convex, axis, out float theta, out float rad, out float sigma, out float zOff);

        int segs = Math.Clamp((int)MathF.Ceiling(deg / 4f), 2, 96);
        int segsS = axis == BendAxis.X ? 1 : segs;
        int segsT = axis == BendAxis.Y ? 1 : segs;
        if (axis == BendAxis.Both)
        {
            // Both subdivides two axes, so the quad count is squared.
            segsS = segsT = Math.Min(segs, 32);
        }

        int verts = segsS * segsT * 6;
        var pos = new float3[verts];
        var uv = new float2[verts];

        int k = 0;
        for (int i = 0; i < segsS; i++)
        {
            float s0 = -0.5f + (float)i / segsS;
            float s1 = -0.5f + (float)(i + 1) / segsS;

            for (int j = 0; j < segsT; j++)
            {
                float t0 = -0.5f + (float)j / segsT;
                float t1 = -0.5f + (float)(j + 1) / segsT;

                float3 bl = CurvePoint(s0, t0, theta, rad, sigma, zOff, axis);
                float3 tl = CurvePoint(s0, t1, theta, rad, sigma, zOff, axis);
                float3 br = CurvePoint(s1, t0, theta, rad, sigma, zOff, axis);
                float3 tr = CurvePoint(s1, t1, theta, rad, sigma, zOff, axis);

                // v = 1 at the geometric top, matching the bottom-up texture store.
                float2 uvBl = new float2(s0 + 0.5f, t0 + 0.5f);
                float2 uvTl = new float2(s0 + 0.5f, t1 + 0.5f);
                float2 uvBr = new float2(s1 + 0.5f, t0 + 0.5f);
                float2 uvTr = new float2(s1 + 0.5f, t1 + 0.5f);

                pos[k] = tl; uv[k++] = uvTl;
                pos[k] = tr; uv[k++] = uvTr;
                pos[k] = br; uv[k++] = uvBr;
                pos[k] = tl; uv[k++] = uvTl;
                pos[k] = br; uv[k++] = uvBr;
                pos[k] = bl; uv[k++] = uvBl;
            }
        }

        return new CurvedMesh
        {
            Pos = CreateBuffer(r, "McWorldScreen curvePos", pos),
            Uv = CreateBuffer(r, "McWorldScreen curveUv", uv),
            Verts = verts,
        };
    }

    private static void EnsureMeshes()
    {
        Renderer? r = null;
        foreach (var s in Instances)
        {
            if (!s.Enabled || s.HitOnly || s.CurvatureDeg <= 0) continue;
            var key = (s.CurvatureDeg, s.Convex, s.Bend);
            if (_meshes.ContainsKey(key)) continue;
            r ??= Program.GetRenderer();
            _meshes[key] = BuildCurved(key.Item1, key.Item2, key.Item3, r);
        }
    }

    /// Part screen geometry, expanded to a non-indexed triangle list with V
    /// flipped: glTF UVs are v=0 at the image top, our textures are bottom-up.
    /// NOT gated on Enabled — the light frame needs the cache even when the
    /// screen is off.
    private static void EnsurePartMeshes()
    {
        Renderer? r = null;
        foreach (var s in Instances)
        {
            if (!s.HitOnly) continue;
            if (!McMonitorPart.EnsureMeshCache(s)) continue;

            MeshReference? mesh = s.PartScreenMesh;
            if (mesh is null || _partMeshes.ContainsKey(mesh)) continue;
            if (McMonitorPart.GeometryFor(mesh) is not { } g || g.Idx.Length < 3) continue;

            int n = g.Idx.Length;
            var pos = new float3[n];
            var uv = new float2[n];
            for (int i = 0; i < n; i++)
            {
                int k = g.Idx[i];
                pos[i] = g.Pos[k];
                uv[i] = new float2(g.Uv[k].X, 1f - g.Uv[k].Y);
            }

            r ??= Program.GetRenderer();
            _partMeshes[mesh!] = new CurvedMesh
            {
                Pos = CreateBuffer(r, "McWorldScreen partPos", pos),
                Uv = CreateBuffer(r, "McWorldScreen partUv", uv),
                Verts = n,
            };
            McLog.Line($"part screen mesh '{mesh.Id}': {n} verts, {_partMeshes.Count} cached");
        }
    }

    private static CurvedMesh? Lookup(Screen s)
        => s.CurvatureDeg > 0 && _meshes.TryGetValue((s.CurvatureDeg, s.Convex, s.Bend), out var m)
            ? m : null;

    // ================= install =================

    public static void Install()
    {
        _harmony = new Harmony(HarmonyId);

        try
        {
            var target = typeof(SuperMeshRenderSystem).GetMethod(
                "RenderTranslucencyPass",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var post = typeof(McWorldScreen).GetMethod(nameof(Postfix),
                BindingFlags.Static | BindingFlags.Public);

            if (target is null || post is null)
                McLog.Line("RenderTranslucencyPass not found; world screens disabled");
            else
            {
                _harmony.Patch(target, postfix: new HarmonyMethod(post));
                McLog.Line("world screen hook installed (RenderTranslucencyPass)");
            }
        }
        catch (Exception ex) { McLog.Error("world screen install", ex); }

        try
        {
            var pre = typeof(Vehicle).GetMethod("OnPreRender",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var prePost = typeof(McWorldScreen).GetMethod(nameof(PreRenderPostfix),
                BindingFlags.Static | BindingFlags.Public);

            if (pre is null || prePost is null)
                McLog.Line("Vehicle.OnPreRender not found; screen lights disabled");
            else
            {
                _harmony.Patch(pre, postfix: new HarmonyMethod(prePost));
                McLog.Line("world screen light hook installed (Vehicle.OnPreRender)");
            }
        }
        catch (Exception ex) { McLog.Error("world screen light install", ex); }

        try
        {
            var win = Program.GetWindow();
            win.OnCursorPos += OnCursorPos;
            win.OnMouseButton += OnMouseButton;
            win.OnScroll += OnScroll;
            win.OnFocus += OnWindowFocus;
            _subscribed = true;
        }
        catch (Exception ex) { McLog.Error("world screen subscribe", ex); }
    }

    public static void Uninstall()
    {
        try { _harmony?.UnpatchAll(HarmonyId); } catch { }
        _harmony = null;

        if (_subscribed)
        {
            if (!McDebug.ShuttingDown)
            {
                try
                {
                    var win = Program.GetWindow();
                    win.OnCursorPos -= OnCursorPos;
                    win.OnMouseButton -= OnMouseButton;
                    win.OnScroll -= OnScroll;
                    win.OnFocus -= OnWindowFocus;
                }
                catch { }
            }
            _subscribed = false;
        }

        Release();

        // The renderer may already be disposing at unload — WaitIdle on a dead
        // device is a native crash. Leaking at process exit is harmless.
        if (!McDebug.ShuttingDown)
        {
            try
            {
                Program.GetRenderer().Device.WaitIdle();
                _renderer?.Dispose();
                _plateNormal?.Dispose();
                _plateHover?.Dispose();
                foreach (var m in _meshes.Values) m.Dispose();
                foreach (var m in _partMeshes.Values) m.Dispose();
            }
            catch (Exception ex) { McLog.Error("world screen dispose", ex); }
        }

        _meshes.Clear();
        _partMeshes.Clear();
        McMonitorPart.ClearGeometry();
        _pods.Clear();
        _pendingCapture = null;
        _resumeOnGrab = null;
        _escDown = false;
        _tabsInitialised = false;
        _noSignalValid = false;
        _noSignalTried = false;
        _renderer = null;
        _plateNormal = null;
        _plateHover = null;
    }

    // ================= raw input (captured only) =================

    private static bool CaptureValid =>
        _captured is not null && HostAlive(_captured, out _);

    private static void OnCursorPos(GlfwWindow window, double2 pos)
    {
        if (!CaptureValid) { _haveLastCursor = false; return; }
        if (_haveLastCursor && Game is { } g)
        {
            double dx = pos.X - _lastCursor.X, dy = pos.Y - _lastCursor.Y;
            if (dx != 0.0 || dy != 0.0)
                g.Enqueue(new McInput(McInput.Look, 0, 0,
                    dx * LookSensitivity, dy * LookSensitivity));
        }
        _lastCursor = pos;
        _haveLastCursor = true;
    }

    private static void OnMouseButton(GlfwWindow window, GlfwMouseButton button,
                                      GlfwButtonAction action, GlfwModifier mods)
    {
        if (!CaptureValid || Game is not { } g) return;
        int b = button switch
        {
            GlfwMouseButton.Number1 => 0,
            GlfwMouseButton.Number2 => 1,
            GlfwMouseButton.Number3 => 2,
            _ => -1,
        };
        if (b < 0) return;
        g.Enqueue(new McInput(McInput.Button, b,
            action == GlfwButtonAction.Press ? McNative.GLFW_PRESS : McNative.GLFW_RELEASE));
    }

    private static void OnScroll(GlfwWindow window, double2 offset)
    {
        if (!CaptureValid || offset.Y == 0.0 || Game is not { } g) return;
        g.Enqueue(new McInput(McInput.Scroll, 0, 0, offset.Y));
    }

    private static void OnWindowFocus(GlfwWindow window, GlfwFocusEvent focusEvent)
    {
        if (focusEvent == GlfwFocusEvent.LostFocus) Release();
    }

    // ================= lighting =================

    private static readonly ushort[] SrgbLut = BuildSrgbLut();
    private static float3 _avgLinear;
    private static bool _avgValid;
    private static int _sampleTick;
    private static float3 _plateAvg;
    private static bool _plateAvgValid;

    private static float3 _noSignalAvg;
    private static bool _noSignalValid;
    private static bool _noSignalTried;

    private static ushort[] BuildSrgbLut()
    {
        var t = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            float c = i / 255f;
            float lin = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
            t[i] = (ushort)Math.Clamp((int)MathF.Round(lin * 1024f), 0, 1024);
        }
        return t;
    }

    /// Stride-sampled mean, temporally smoothed. The origin jitters per sample
    /// so periodic content can't alias against a fixed stride.
    private static void SampleAverage(byte[] rgba, int w, int h)
    {
        int every = Math.Max(1, LightSampleEvery);
        if ((_sampleTick++ % every) != 0) return;

        int stride = Math.Max(1, LightSampleStride);
        int ox = (_sampleTick * 7) % stride;
        int oy = (_sampleTick * 5) % stride;
        if (rgba.Length < w * h * 4) return;

        long r = 0, g = 0, b = 0;
        int n = 0;
        for (int y = oy; y < h; y += stride)
        {
            int row = y * w;
            for (int x = ox; x < w; x += stride)
            {
                int i = (row + x) * 4;
                r += SrgbLut[rgba[i]];
                g += SrgbLut[rgba[i + 1]];
                b += SrgbLut[rgba[i + 2]];
                n++;
            }
        }
        if (n == 0) return;

        float inv = 1f / (n * 1024f);
        var target = new float3(r * inv, g * inv, b * inv);
        _avgLinear = _avgValid
            ? _avgLinear + (target - _avgLinear) * Math.Clamp(LightSmoothing, 0.01f, 1f)
            : target;
        _avgValid = true;
    }

    private static float3 PlateAverage()
    {
        if (_plateAvgValid) return _plateAvg;
        _plateAvg = MeanOf(McPanelTexture.Normal, McPanelTexture.Width, McPanelTexture.Height, 4);
        _plateAvgValid = true;
        return _plateAvg;
    }

    /// Average of the no-signal card, computed once and kept for the session.
    /// TextureAsset has no confirmed decoded-RGBA accessor, so this is a
    /// hardcoded dark gray typical of a no-signal card. Replace with the exact
    /// linear RGB average of McScreenPlaceholder.png if you know it.
    private static float3 NoSignalAverage()
    {
        if (_noSignalValid) return _noSignalAvg;
        if (_noSignalTried) return new float3(0.05f, 0.05f, 0.05f);
        _noSignalTried = true;

        _noSignalAvg = new float3(0.05f, 0.05f, 0.05f);
        _noSignalValid = true;
        McLog.Line($"no-signal average: fallback {_noSignalAvg.X:F3},{_noSignalAvg.Y:F3},{_noSignalAvg.Z:F3}");
        return _noSignalAvg;
    }

    private static float3 TintOf(float3 avg)
    {
        float peak = MathF.Max(avg.X, MathF.Max(avg.Y, avg.Z));
        return peak > 1e-5f ? avg / peak : new float3(1f, 1f, 1f);
    }

    private static float Luminance(float3 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    private static float3 MeanOf(byte[] rgba, int w, int h, int stride)
    {
        long r = 0, g = 0, b = 0;
        int n = 0;
        for (int y = 0; y < h; y += stride)
        {
            int row = y * w;
            for (int x = 0; x < w; x += stride)
            {
                int i = (row + x) * 4;
                r += SrgbLut[rgba[i]];
                g += SrgbLut[rgba[i + 1]];
                b += SrgbLut[rgba[i + 2]];
                n++;
            }
        }
        if (n == 0) return new float3(0f, 0f, 0f);
        float inv = 1f / (n * 1024f);
        return new float3(r * inv, g * inv, b * inv);
    }

    /// Fires once per vessel. Emit only for screens hosted by THIS vessel.
    /// Part proxies use the real mesh frame; free screens use their quad model.
    public static void PreRenderPostfix(Vehicle __instance, IViewport inViewport)
    {
        if (!LightEnabled || !WorldOn) return;
        if (McDebug.ShuttingDown) return;
        if (Program.Editor is not null) return;
        if (__instance is null || __instance.IsDisposed || __instance is KittenEva) return;
        if (inViewport is null || !inViewport.IsMain()) return;

        try
        {
            Camera cam = inViewport.GetCamera();
            if (cam is null) { _lightDebug = "light: no camera"; return; }

            bool playing = Playing;
            float3 liveAvg = playing ? _avgLinear : PlateAverage();
            float3 offAvg = NoSignalAverage();
            float3 liveColour = TintOf(liveAvg);
            float3 offColour = TintOf(offAvg);
            float liveLum = Luminance(liveAvg);

            int emitted = 0;
            foreach (var s in Instances)
            {
                // Deliberately NOT gated on s.Enabled — the light is its own
                // switch. Intensity 0 still skips, so a zeroed slider is quiet.
                if (!s.LightOn || s.LightIntensity <= 0f) continue;
                if (s.HostVehicle != __instance) continue;

                // A disabled screen shows the no-signal card, so its light
                // takes that card's average rather than the game's.
                bool on = s.Enabled;
                if (on && playing && (!_avgValid || liveLum < 0.004f)) continue;
                float3 colour = on ? liveColour : offColour;

                // Part proxy: the light frame comes from the real mesh, not a
                // quad built from WidthMeters/OffsetY.
                if (s.HitOnly)
                {
                    if (!McMonitorPart.TryGetScreenFrame(s, cam,
                            out float3 pc, out float3 pn, out float pspan)) continue;
                    if (!WithinRange(MathF.Sqrt(float3.Dot(pc, pc)))) continue;

                    float3 lp = pc + pn * (0.05f + 0.25f * pspan);
                    Program.LightSystem.CreateLightInstance(
                        Light.CreatePointLight(new double3(lp.X, lp.Y, lp.Z),
                                               pspan * 2f, colour, s.LightIntensity,
                                               ELightFlags.CastsShadows | ELightFlags.SoftShadows),
                        inViewport);
                    emitted++;
                    continue;
                }

                if (!TryComputeModelEgo(out float4x4 model, s, cam)) continue;
                if (!InRange(model)) continue;
                if (EmitOne(inViewport, model, colour, s)) emitted++;
            }
            if (emitted > 0)
                _lightDebug = $"light: {emitted} on '{__instance.Id}', lum={liveLum:F3}";
        }
        catch (Exception ex)
        {
            _lightDebug = "light: FAILED (see log)";
            McLog.Error("world screen lights", ex);
            LightEnabled = false;
        }
    }

    private static bool EmitOne(IViewport viewport, float4x4 model, float3 colour, Screen s)
    {
        float3 ax = new float3(model.M11, model.M12, model.M13);
        float3 ay = new float3(model.M21, model.M22, model.M23);
        float3 az = new float3(model.M31, model.M32, model.M33);

        float w = MathF.Sqrt(float3.Dot(ax, ax));
        float h = MathF.Sqrt(float3.Dot(ay, ay));
        float nl = MathF.Sqrt(float3.Dot(az, az));
        if (nl < 1e-6f || w < 1e-4f || h < 1e-4f) return false;
        float3 n = az / nl;

        // Surface centre, not the mount origin: convex arcs sit forward of it.
        float3 centre = float3.Transform(SurfaceCentreLocal(s), model);

        // Chord, not arc length, is the physical extent that matters for falloff.
        float frac = ChordFraction(s.CurvatureDeg);
        float chordW = s.Bend == BendAxis.X ? w : frac * w;
        float chordH = s.Bend == BendAxis.Y ? h : frac * h;
        float radius = MathF.Max(chordW, chordH) * 2f;
        float3 pos = centre + n * (0.05f + 0.25f * MathF.Min(chordW, chordH));

        // Always shadow-casting, matching KSA's own exhaust lights.
        const ELightFlags flags = ELightFlags.CastsShadows | ELightFlags.SoftShadows;

        Program.LightSystem.CreateLightInstance(
            Light.CreatePointLight(new double3(pos.X, pos.Y, pos.Z),
                                   radius, colour, s.LightIntensity, flags),
            viewport);
        return true;
    }

    private static float3 SurfaceCentreLocal(Screen s)
    {
        if (s.CurvatureDeg <= 0) return float3.Zero;
        CurveParams(s.CurvatureDeg, s.Convex, s.Bend, out _, out _, out _, out float zOff);
        return new float3(0f, 0f, zOff);
    }

    /// Chord / arc-length ratio along a bent centre line. 1 when flat.
    private static float ChordFraction(int deg)
    {
        if (deg <= 0) return 1f;
        float theta = deg * (MathF.PI / 180f);
        return 2f * MathF.Sin(theta * 0.5f) / theta;
    }

    // ================= per-frame =================

    /// Driven from [Tick] on Program.OnPreRender, so it runs with KSA's UI on
    /// or off. Interaction lives here rather than in OnGui — that hook stops
    /// firing when the UI is hidden, which made the monitors uninteractable.
    ///
    /// ImGui IO is still valid here: Program.PrepareImGui calls
    /// ImGuiBackend.NewFrame + ImGui.NewFrame unconditionally, before the
    /// DrawUI gates, so the backend keeps feeding it from GLFW.
    public static void Tick()
    {
        if (McDebug.ShuttingDown) return;

        // Parts churn while editing; don't rebuild the instance list mid-edit.
        if (Program.Editor is null)
        {
            try { McMonitorPart.SyncAll(); }
            catch (Exception ex) { McLog.Error("monitor part sync", ex); }
        }

        // Only does anything when BindlessScreen is on.
        try { McMonitorPart.Tick(); }
        catch (Exception ex) { McLog.Error("monitor part tick", ex); }

        try { EnsureMeshes(); }
        catch (Exception ex) { McLog.Error("curved mesh build", ex); }

        try { EnsurePartMeshes(); }
        catch (Exception ex) { McLog.Error("part mesh build", ex); }

        try { TickInteraction(); }
        catch (Exception ex) { McLog.Error("world screen input", ex); }
    }

    /// ImGui window drawing only. Needs an open ImGui frame, so it stays on
    /// the GUI hook and is skipped with the UI hidden — which is correct, the
    /// settings window shouldn't draw then anyway.
    public static void OnGui()
    {
        if (McDebug.ShuttingDown) return;

        try { DrawSettingsWindow(); }
        catch (Exception ex) { McLog.Error("world screen settings", ex); }
    }

    /// Ego space is camera-centred, so the model's translation row IS the
    /// camera-to-panel vector.
    private static bool InRange(float4x4 model)
    {
        float3 c = new float3(model.M41, model.M42, model.M43);
        return WithinRange(MathF.Sqrt(float3.Dot(c, c)));
    }

    private static bool WithinRange(float metres) => metres <= MathF.Max(1f, MaxRenderDistanceM);

    private static void TickInteraction()
    {
        foreach (var s in Instances) s.Hovered = false;
        _hovered = null;

        if (_captured is not null && !HostAlive(_captured, out _)) Release();

        if (McDebug.ShuttingDown) { Release(); return; }
        if (Program.Editor is not null) { Status = "editor"; Release(); return; }
        if (!WorldOn) { Status = "window mode"; Release(); return; }
        if (!Interactive) { Status = "interaction off"; Release(); return; }

        Camera cam = Program.GetCamera();
        if (cam is null) { Status = "no camera"; Release(); return; }

        var io = ImGui.GetIO();
        bool ui = UiOwnsMouse();

        // One ray per frame, not one matrix inverse per instance.
        bool haveRay = TryMouseRay(cam, io.MousePos, out float3 dir);

        Screen? best = null;
        float bestT = float.MaxValue, bestU = 0f, bestV = 0f;

        if (haveRay)
        {
            foreach (var s in Instances)
            {
                if (!s.Enabled) continue;

                // Monitor-part proxy: distance comes from the raycast against
                // the real mesh, not a synthetic quad model.
                if (s.HitOnly)
                {
                    if (!McMonitorPart.TryHitProxy(s, dir, out float pu, out float pv, out float pt))
                        continue;
                    s.DistanceM = pt;
                    if (!WithinRange(pt) || pt >= bestT) continue;
                    best = s; bestT = pt; bestU = pu; bestV = pv;
                    continue;
                }

                if (!TryComputeModelEgo(out float4x4 model, s, cam)) continue;
                float3 mc = new float3(model.M41, model.M42, model.M43);
                s.DistanceM = MathF.Sqrt(float3.Dot(mc, mc));
                if (!InRange(model)) continue;
                if (!TryHit(model, dir, s, out float u, out float v, out float t)) continue;
                if (t >= bestT) continue;
                best = s; bestT = t; bestU = u; bestV = v;
            }
        }

        if (best is not null)
        {
            best.Hovered = true; best.HitT = bestT; best.U = bestU; best.V = bestV;
            _hovered = best;
            if (!_loggedHit)
            {
                _loggedHit = true;
                McLog.Line($"world screen hit '{best.Name}' on '{best.HostVehicle?.Id}'" +
                           (best.HitOnly ? " (part)" : ""));
            }
        }

        bool hit = best is not null;
        _rayDebug = hit
            ? $"'{best!.Name}'{(best.HitOnly ? " [part]" : "")} t={bestT:F1}m " +
              $"uv=({bestU:F3},{bestV:F3}) ndc=({_rayNdc.X:F3},{_rayNdc.Y:F3}) HIT"
            : haveRay
                ? $"no panel under cursor  ndc=({_rayNdc.X:F3},{_rayNdc.Y:F3})"
                : "cursor outside viewport";

        // ---- stopped: the plate's Play button ------------------------------
        if (!Playing)
        {
            Release();

            // Esc during startup cancels the armed capture.
            if (ImGui.IsKeyPressed(ImGuiKey.Escape)) _pendingCapture = null;

            bool over = hit && !ui && McPanelTexture.HitButton(bestU, bestV);
            if (over && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                McLog.Line($"Play clicked on '{best!.Name}'");
                _pendingCapture = best;
                _pendingCaptureFrames = PendingCaptureWindow;
                RequestPlay?.Invoke();
                Status = "starting";
                return;
            }
            if (hit && !ui) ImGui.SetNextFrameWantCaptureMouse(true);
            Status = over ? "Play Minecraft" : (hit ? "hovering plate" : "idle - aim at a plate");
            return;
        }

        var game = Game!;
        bool gameGrab = game.GameGrabbed;

        // A Play click armed a capture. Consume it once the game is grabbed —
        // deliberately NOT requiring a hit, since the cursor may have drifted
        // off the panel while the level generated.
        if (_pendingCapture is { } pending)
        {
            if (!HostAlive(pending, out _) || !pending.Enabled || !pending.CaptureAllowed)
            {
                _pendingCapture = null;
            }
            else if (gameGrab)
            {
                Engage(pending);
                Status = $"captured '{pending.Name}'";
                return;
            }
            else if (--_pendingCaptureFrames <= 0)
            {
                _pendingCapture = null;   // opened in a menu; stop waiting
            }
        }

        // Return to Game / Esc closed the pause menu. Re-capture the panel we
        // were on. No hit required and no frame budget — browsing the options
        // can take as long as it takes.
        if (gameGrab && _resumeOnGrab is { } resume)
        {
            _resumeOnGrab = null;
            if (HostAlive(resume, out _) && resume.Enabled && resume.CaptureAllowed)
            {
                Engage(resume);
                Status = $"captured '{resume.Name}'";
                return;
            }
        }

        if (_captured is not null)
        {
            ForwardKeys(game);
            _forwarding = true;
            ImGui.SetNextFrameWantCaptureKeyboard(true);
            ImGui.SetNextFrameWantCaptureMouse(true);

            if (ImGui.IsKeyPressed(ImGuiKey.Escape) || !gameGrab)
            {
                // Esc does both: it's forwarded above, so the game opens its
                // menu and un-grabs. Remember the panel so closing the menu
                // re-captures it. Set AFTER Release, which clears the memory.
                var was = _captured;
                Release();
                _resumeOnGrab = was;
            }

            Status = $"captured '{_captured?.Name}' - Esc to release";
            return;
        }

        if (!hit)
        {
            // A deliberate click off the panel cancels the resume, so you can
            // still get your mouse back without being dragged in.
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) _resumeOnGrab = null;
            StopForwarding();
            Status = "no panel under cursor";
            return;
        }
        if (ui) { StopForwarding(); Status = "ImGui owns the mouse"; return; }

        game.Enqueue(new McInput(McInput.Cursor, 0, 0, bestU * _texW, (1f - bestV) * _texH));

        // A click on the panel while the game is in a menu is a "return to
        // game" click. The menu consumes it, so no fresh click edge survives
        // to capture with — arm the resume and let the grab rising edge do the
        // capture. Without this, clicking off-panel first (which clears the
        // arm above) left the screen permanently uncaptured.
        if (!gameGrab && best.CaptureAllowed && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            _resumeOnGrab = best;

        // Capture only when the screen allows it. When it doesn't, the click
        // falls through to the normal forwarding below, so the screen stays
        // interactive without ever locking the mouse.
        if (gameGrab && best.CaptureAllowed && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Engage(best!);

            // The engaging click must ALSO reach Minecraft. The raw GLFW
            // handler dropped it (capture wasn't set when the press arrived),
            // so without this every GUI button needed two clicks.
            game.Enqueue(new McInput(McInput.Button, 0, McNative.GLFW_PRESS));

            // Fast click: press and release in the same frame. The GLFW release
            // already fired before capture was set, so the raw handler dropped
            // it too — send it here or the game thinks the button is held.
            if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
                game.Enqueue(new McInput(McInput.Button, 0, McNative.GLFW_RELEASE));

            Status = $"captured '{best!.Name}'";
            return;
        }

        for (int b = 0; b < 3; b++)
        {
            var mb = (ImGuiMouseButton)b;
            if (ImGui.IsMouseClicked(mb))
                game.Enqueue(new McInput(McInput.Button, b, McNative.GLFW_PRESS));
            if (ImGui.IsMouseReleased(mb))
                game.Enqueue(new McInput(McInput.Button, b, McNative.GLFW_RELEASE));
        }
        if (Math.Abs(io.MouseWheel) > 0.01)
            game.Enqueue(new McInput(McInput.Scroll, 0, 0, io.MouseWheel));

        ForwardKeys(game);
        _forwarding = true;
        ImGui.SetNextFrameWantCaptureMouse(true);
        ImGui.SetNextFrameWantCaptureKeyboard(true);
        Status = gameGrab
            ? (best.CaptureAllowed ? $"'{best!.Name}' - click to capture" : $"'{best!.Name}' - capture off")
            : "menu - clicks go to GUI";
    }

    private static void ForwardKeys(McGameThread game)
    {
        bool esc = ImGui.IsKeyDown(ImGuiKey.Escape);

        foreach (var (imKey, glfwKey) in McKeyMap.Pairs)
        {
            // Escape: physical rising/falling edge only. IsKeyPressed defaults
            // to repeat = true, and Minecraft's own repeat filter only catches
            // GLFW_REPEAT — we send PRESS, so repeating it toggled the pause
            // menu over and over while the key was held.
            if (imKey == ImGuiKey.Escape)
            {
                if (esc && !_escDown)
                    game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
                if (!esc && _escDown)
                    game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
                continue;
            }

            if (ImGui.IsKeyPressed(imKey))
                game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
            if (ImGui.IsKeyReleased(imKey))
                game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
        }

        _escDown = esc;
    }

    /// Ego-space ray through the cursor. The camera is the ego origin, so the
    /// ray starts at zero and only the direction is needed.
    ///
    /// NDC is computed against the GAME viewport's rect, not ImGui's main
    /// viewport. Those differ under DPI-scaled viewports or when the game
    /// viewport doesn't fill the window, and using the wrong one skews every
    /// ray so hits land offset from where the cursor visually is.
    private static bool TryMouseRay(Camera cam, float2 mouse, out float3 dir)
    {
        dir = float3.Zero;

        IGameViewport vp = Program.MainViewport;
        float2 pos = vp.Position;
        int2 size = vp.Size;
        if (size.X < 1 || size.Y < 1) return false;

        float nx = (mouse.X - pos.X) / size.X * 2f - 1f;
        float ny = (mouse.Y - pos.Y) / size.Y * 2f - 1f;
        _rayNdc = new float2(nx, ny);
        if (nx < -1f || nx > 1f || ny < -1f || ny > 1f) return false;

        if (!float4x4.Invert(cam.MVP.viewProjection, out float4x4 invVP)) return false;

        // Sample a MID depth — NDC z=0 is the far plane, at infinity in
        // reverse-Z, so its W collapses to ~0.
        float4 h = float4.Transform(new float4(nx, ny, 0.5f, 1f), invVP);
        if (MathF.Abs(h.W) < 1e-12f) return false;

        float3 p = h.XYZ / h.W;
        float pl = MathF.Sqrt(float3.Dot(p, p));
        if (pl < 1e-9f) return false;

        dir = p / pl;
        return true;
    }

    /// Ray vs a free screen's surface. UV in [0,1], v = 1 at the top.
    private static bool TryHit(float4x4 model, float3 dir, Screen s,
                               out float u, out float v, out float t)
        => s.CurvatureDeg <= 0
            ? HitPlane(model, dir, out u, out v, out t)
            : HitCurved(model, dir, s, out u, out v, out t);

    private static bool HitPlane(float4x4 model, float3 dir,
                                 out float u, out float v, out float t)
    {
        u = v = 0f; t = 0f;

        float3 ax = new float3(model.M11, model.M12, model.M13);
        float3 ay = new float3(model.M21, model.M22, model.M23);
        float3 az = new float3(model.M31, model.M32, model.M33);
        float3 c = new float3(model.M41, model.M42, model.M43);

        float nl = MathF.Sqrt(float3.Dot(az, az));
        if (nl < 1e-9f) return false;
        float3 n = az / nl;

        float denom = float3.Dot(dir, n);
        if (MathF.Abs(denom) < 1e-6f) return false;
        t = float3.Dot(c, n) / denom;
        if (t <= 0f) return false;

        float3 rel = dir * t - c;
        float xx = float3.Dot(ax, ax), yy = float3.Dot(ay, ay);
        if (xx < 1e-12f || yy < 1e-12f) return false;

        u = float3.Dot(rel, ax) / xx + 0.5f;
        v = float3.Dot(rel, ay) / yy + 0.5f;
        return u >= 0f && u <= 1f && v >= 0f && v <= 1f;
    }

    /// Y and X are cylinders about the corresponding local axis; Both is a
    /// sphere. All three share the centre (0, 0, sigma*rad + zOff) and radius.
    private static bool HitCurved(float4x4 model, float3 dirEgo, Screen s,
                                  out float u, out float v, out float t)
    {
        u = v = 0f; t = 0f;

        if (!float4x4.Invert(model, out float4x4 inv)) return false;

        // Camera is the ego origin; w = 0 drops the translation for the direction.
        float3 o = new float3(inv.M41, inv.M42, inv.M43);
        float3 d = float4.Transform(new float4(dirEgo, 0f), inv).XYZ;

        CurveParams(s.CurvatureDeg, s.Convex, s.Bend,
                    out float theta, out float rad, out float sigma, out float zOff);

        float zc = sigma * rad + zOff;
        float wz = o.Z - zc;

        float a, b, cc;
        if (s.Bend == BendAxis.Both)
        {
            a = d.X * d.X + d.Y * d.Y + d.Z * d.Z;
            b = 2f * (o.X * d.X + o.Y * d.Y + wz * d.Z);
            cc = o.X * o.X + o.Y * o.Y + wz * wz - rad * rad;
        }
        else if (s.Bend == BendAxis.X)
        {
            a = d.Y * d.Y + d.Z * d.Z;
            b = 2f * (o.Y * d.Y + wz * d.Z);
            cc = o.Y * o.Y + wz * wz - rad * rad;
        }
        else
        {
            a = d.X * d.X + d.Z * d.Z;
            b = 2f * (o.X * d.X + wz * d.Z);
            cc = o.X * o.X + wz * wz - rad * rad;
        }

        if (a < 1e-12f) return false;             // ray parallel to the axis
        float disc = b * b - 4f * a * cc;
        if (disc < 0f) return false;

        float sq = MathF.Sqrt(disc);
        float t0 = (-b - sq) / (2f * a);
        float t1 = (-b + sq) / (2f * a);

        float half = theta * 0.5f + 1e-4f;
        float bestEgo = float.MaxValue;
        bool found = false;

        for (int i = 0; i < 2; i++)
        {
            float tl = i == 0 ? t0 : t1;
            if (tl <= 0f) continue;

            float3 hit = o + d * tl;
            float su, sv;                          // params in [-0.5, 0.5]

            if (s.Bend == BendAxis.Both)
            {
                // Recover the radial arc parameter, then split it back into s/t.
                float vx = hit.X, vy = hit.Y;
                float w = -sigma * (hit.Z - zc);
                float rho = MathF.Sqrt(vx * vx + vy * vy);
                float alpha = MathF.Atan2(rho, w);
                float beta = MathF.Atan2(vy, vx);
                su = alpha * MathF.Cos(beta) / theta;
                sv = alpha * MathF.Sin(beta) / theta;
            }
            else if (s.Bend == BendAxis.X)
            {
                if (MathF.Abs(hit.X) > 0.5f) continue;
                float psi = MathF.Atan2(hit.Y, sigma * (zc - hit.Z));
                if (MathF.Abs(psi) > half) continue;
                su = hit.X;
                sv = psi / theta;
            }
            else
            {
                if (MathF.Abs(hit.Y) > 0.5f) continue;
                float phi = MathF.Atan2(hit.X, sigma * (zc - hit.Z));
                if (MathF.Abs(phi) > half) continue;
                su = phi / theta;
                sv = hit.Y;
            }

            if (MathF.Abs(su) > 0.5f + 1e-4f || MathF.Abs(sv) > 0.5f + 1e-4f) continue;

            // Local t is not ego distance (the model carries non-uniform scale).
            float3 ego = float3.Transform(hit, model);
            float te = MathF.Sqrt(float3.Dot(ego, ego));
            if (te >= bestEgo) continue;

            bestEgo = te;
            u = su + 0.5f;
            v = sv + 0.5f;
            found = true;
        }

        if (!found) return false;
        t = bestEgo;
        return u >= 0f && u <= 1f && v >= 0f && v <= 1f;
    }

    // ================= cursor ownership =================

    private static void Engage(Screen s)
    {
        // Any engage supersedes both arms, so neither can fire twice.
        _pendingCapture = null;
        _resumeOnGrab = null;
        if (_captured == s) return;
        _captured = s;
        _haveLastCursor = false;
        ApplyCursor(true);

        // Clean slate, then restore whatever is physically held. Without the
        // clear, stale state from a previous session survives; without the
        // resync, a key held across the boundary would stick up.
        ResyncInput();
        _forwarding = true;

        McLog.Line($"world screen captured '{s.Name}'");
    }

    private static void Release()
    {
        // Cleared first so every release path drops the resume memory; the
        // menu-release site re-arms it afterwards.
        _resumeOnGrab = null;
        StopForwarding();
        if (_captured is null) { ApplyCursor(false); return; }
        McLog.Line($"world screen released '{_captured.Name}'");
        _captured = null;
        _haveLastCursor = false;
        ApplyCursor(false);
    }

    private static void ApplyCursor(bool locked)
    {
        if (_cursorOwned == locked) return;
        _cursorOwned = locked;

        // GLFW may already be terminated. Track the flag, touch nothing.
        if (McDebug.ShuttingDown) return;

        try
        {
            var win = Program.GetWindow();
            var io = ImGui.GetIO();
            if (locked)
            {
                win.SetInputMode(GlfwInputMode.Cursor, (int)GlfwCursorMode.Disabled);
                if (Glfw.RawMotionSupported())
                    win.SetInputMode(GlfwInputMode.RawMouseMotion, 1);
                io.ConfigFlags |= ImGuiConfigFlags.NoMouse;
            }
            else
            {
                win.SetInputMode(GlfwInputMode.RawMouseMotion, 0);
                GlfwCursorMode mode;
                try { mode = Program.GetController().GetCursorMode(); }
                catch { mode = GlfwCursorMode.Normal; }
                win.SetInputMode(GlfwInputMode.Cursor, (int)mode);
                if (mode != GlfwCursorMode.Normal) io.ConfigFlags |= ImGuiConfigFlags.NoMouse;
                else io.ConfigFlags &= ~ImGuiConfigFlags.NoMouse;
            }
            _haveLastCursor = false;
        }
        catch (Exception ex) { McLog.Error("world screen cursor", ex); }
    }

    // ================= render hook =================

    public static void Postfix(CommandBuffer commandBuffer, bool useCustomRenderPass, IViewport viewport)
    {
        if (!useCustomRenderPass || viewport is null) return;
        if (McDebug.ShuttingDown) return;
        if (Program.Editor is not null) return;
        if (!viewport.IsMain() || !WorldOn) return;
        try { Draw(commandBuffer, viewport); }
        catch (Exception ex)
        {
            McLog.Error("world screen draw", ex);
            McDebug.Display = McDisplayMode.Window;
        }
    }

    private const int SlotGame = 0, SlotPlate = 1, SlotPlateHover = 2;

    private static void Draw(CommandBuffer cmd, IViewport viewport)
    {
        if (Instances.Count == 0) return;
        Camera cam = viewport.GetCamera();
        if (cam is null) return;

        var target = viewport.OffscreenTarget;
        if (target?.ColorAttachment is not { } colorImage ||
            target.DepthAttachment is not { } depthImage) return;

        // Plates are static bitmaps; create and upload once.
        _plateNormal ??= new McTexture();
        if (!_plateNormal.Valid)
            _plateNormal.Upload(McPanelTexture.Normal, McPanelTexture.Width, McPanelTexture.Height);
        _plateHover ??= new McTexture();
        if (!_plateHover.Valid)
            _plateHover.Upload(McPanelTexture.Hover, McPanelTexture.Width, McPanelTexture.Height);
        if (!_plateNormal.Valid || !_plateHover.Valid) return;

        var r = Program.GetRenderer();
        _renderer ??= new ScreenRenderer(r, target, r.MaxFramesInFlight);

        bool playing = Playing;
        _renderer.SetSource(SlotGame, playing ? _textureView : default);
        _renderer.SetSource(SlotPlate, _plateNormal.View);
        _renderer.SetSource(SlotPlateHover, _plateHover.View);
        if (!_renderer.FlushSources()) return;

        float4x4 vp = cam.MVP.viewProjection;

        cmd.PipelineBarrier2(colorImage, ImageBarrierInfo.Presets.ColorAttachmentReadWrite);
        cmd.PipelineBarrier2(depthImage, ImageBarrierInfo.Presets.DepthStencilAttachmentReadWrite);

        var colorAtt = new VkRenderingAttachmentInfo
        {
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            ImageView = colorImage.ImageView,
            ResolveMode = VkResolveModeFlags.None,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
        };
        var depthAtt = new VkRenderingAttachmentInfo
        {
            ImageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
            ImageView = depthImage.ImageView,
            ResolveMode = VkResolveModeFlags.None,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
        };
        var info = new VkRenderingInfo
        {
            RenderArea = new VkRect2D(viewport.Size.X, viewport.Size.Y),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorAtt,
            DepthAttachment = &depthAtt,
        };

        int frameIndex = Program.Instance.ResourceFrameIndex;

        cmd.BeginRendering(in info);
        try
        {
            int lastSlot = -1;
            foreach (var s in Instances)
            {
                if (!s.Enabled) continue;

                int slot = playing ? SlotGame : (s.Hovered ? SlotPlateHover : SlotPlate);
                if (!_renderer.HasSource(slot)) continue;

                // Monitor part: draw its own screen geometry, unlit.
                if (s.HitOnly)
                {
                    if (s.PartScreenMesh is null ||
                        !_partMeshes.TryGetValue(s.PartScreenMesh, out var pm)) continue;
                    if (!McMonitorPart.TryGetScreenEgo(s, cam, out float4x4 ego)) continue;

                    // The engine draws the placeholder at this exact surface
                    // (that's what shows in the editor). Push our unlit quad
                    // 2 mm along the authored normal so it wins the depth test
                    // rather than relying on the compare op.
                    if (McMonitorPart.TryGetScreenFrame(s, cam, out _, out float3 sn, out _))
                        ego = ego * float4x4.CreateTranslation(sn * 0.002f);

                    float3 ec = new float3(ego.M41, ego.M42, ego.M43);
                    if (!WithinRange(MathF.Sqrt(float3.Dot(ec, ec)))) continue;

                    if (slot != lastSlot)
                    {
                        _renderer.Bind(cmd, frameIndex, slot);
                        lastSlot = slot;
                    }
                    _renderer.DrawInstance(cmd, ego * vp, pm);
                    continue;
                }

                if (!TryComputeModelEgo(out float4x4 model, s, cam)) continue;
                if (!InRange(model)) continue;

                if (slot != lastSlot)
                {
                    _renderer.Bind(cmd, frameIndex, slot);
                    lastSlot = slot;
                }
                _renderer.DrawInstance(cmd, model * vp, Lookup(s));
            }
        }
        finally { cmd.EndRendering(); }
    }

    // ================= placement =================

    /// Resolves against the screen's OWN host vessel, never the selection.
    private static bool TryComputeModelEgo(out float4x4 model, Screen s, Camera cam)
    {
        model = float4x4.Identity;
        if (!HostAlive(s, out Vehicle veh)) return false;

        float4x4 scale = float4x4.CreateScale(s.WidthMeters, s.HeightMeters, 1f);
        const float d2r = MathF.PI / 180f;
        float4x4 userRot =
            float4x4.CreateRotationX(s.RotXDeg * d2r) *
            float4x4.CreateRotationY(s.RotYDeg * d2r) *
            float4x4.CreateRotationZ(s.RotZDeg * d2r);
        float4x4 userTrans = float4x4.CreateTranslation(new float3(s.OffsetX, s.OffsetY, s.OffsetZ));

        if (s.Anchor == AnchorMode.Part)
        {
            Part? part = s.FromPart
                ? FindPartByInstanceId(veh, s.PartInstanceId)
                : (s.AnchorInstanceId == 0
                    ? FirstRootPart(veh)
                    : FindPartByInstanceId(veh, s.AnchorInstanceId));
            if (part is null) return false;

            // Rotation and position separately — MatrixAsmb2Ego bakes in the
            // part's own scale, which would fight our width/height.
            double4x4 vehMat = veh.GetMatrixAsmb2Ego(cam);
            double3 partPos = part.PositionEgo(in vehMat);
            doubleQuat partRot = part.Asmb2Ego(veh.Asmb2Ego);

            float4x4 partEgo =
                float4x4.CreateFromQuaternion(floatQuat.Pack(in partRot)) *
                float4x4.CreateTranslation(float3.Pack(in partPos));

            model = scale * userRot * userTrans * partEgo;
            return true;
        }

        // Billboard: camera right/up/forward are the rows of the inverse view.
        double3 centreEcl = veh.GetPositionEcl() + new double3(s.OffsetX, s.OffsetY, s.OffsetZ);
        float3 c = float3.Pack(centreEcl - cam.PositionEcl);

        float4x4.Invert(cam.MVP.view, out float4x4 inv);
        float4x4 basis = float4x4.Identity;
        basis.M11 = inv.M11; basis.M12 = inv.M12; basis.M13 = inv.M13;
        basis.M21 = inv.M21; basis.M22 = inv.M22; basis.M23 = inv.M23;
        basis.M31 = inv.M31; basis.M32 = inv.M32; basis.M33 = inv.M33;

        model = scale * userRot * basis * float4x4.CreateTranslation(c);
        return true;
    }

    /// InstanceId is unique across parts AND subparts, so one scan covers both.
    private static Part? FindPartByInstanceId(Vehicle veh, uint instanceId)
    {
        if (instanceId == 0) return null;
        foreach (Part p in veh.Parts.Parts)
        {
            if (p.InstanceId == instanceId) return p;
            foreach (Part sub in p.SubParts)
                if (sub.InstanceId == instanceId) return sub;
        }
        return null;
    }

    private static Part? FirstRootPart(Vehicle veh)
    {
        foreach (Part p in veh.Parts.Parts)
            if (!p.IsSubPart) return p;
        return null;
    }

    // ================= settings window =================

    private static bool NumberInput(string label, ref float value, float min, float max,
                                    float baseSpeed, string fmt = "%.3f")
    {
        float speed = MathF.Max(1e-6f, baseSpeed * InputSensitivity);
        float v = value;
        ImGui.SetNextItemWidth(180f);
        bool changed = ImGui.DragFloat((ImString)label, ref v, speed, min, max, (ImString)fmt);
        if (changed) value = Math.Clamp(v, min, max);
        return changed;
    }

    /// Unclamped above: DragFloat with min == max disables ImGui's clamp.
    private static bool NumberInputFree(string label, ref float value, float min,
                                        float baseSpeed, string fmt = "%.3f")
    {
        float speed = MathF.Max(1e-6f, baseSpeed * InputSensitivity);
        float v = value;
        ImGui.SetNextItemWidth(180f);
        bool changed = ImGui.DragFloat((ImString)label, ref v, speed, 0f, 0f, (ImString)fmt);
        if (changed) value = MathF.Max(min, v);
        return changed;
    }

    /// Four colours so the label stays near-white on the saturated fill
    /// regardless of the host console theme. Always pair with PopButtonPalette.
    private static void PushButtonPalette(in float4 idle, in float4 hover, in float4 active)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, idle);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, active);
        ImGui.PushStyleColor(ImGuiCol.Text, ButtonLabel);
    }

    private static void PopButtonPalette() => ImGui.PopStyleColor(4);

    private static void PushGreenButton() => PushButtonPalette(GreenIdle, GreenHover, GreenActive);
    private static void PushRedButton() => PushButtonPalette(RedIdle, RedHover, RedActive);

    /// Centre a window on the main viewport the first time it appears, and
    /// keep its default height inside the screen so a tall panel can't open
    /// with its footer off the bottom.
    private static void PlaceFirstUse(float width, float height)
    {
        float2 screen = float2.Unpack(Program.GetWindow().Size);
        float h = MathF.Min(height, MathF.Max(320f, screen.Y - 80f));
        ImGui.SetNextWindowSize(new float2(width, h), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().Pos + screen * 0.5f,
                               ImGuiCond.FirstUseEver,
                               new float2?(new float2(0.5f, 0.5f)));
    }

    public static void DrawSettingsWindow()
    {
        if (!SettingsOpen) return;

        PlaceFirstUse(480f, 900f);
        if (!ImGui.Begin((ImString)"Screen Spawner", ref SettingsOpen, ImGuiWindowFlags.None))
        {
            ImGui.End();
            return;
        }

        if (ImGui.BeginTabBar((ImString)"SpawnerTabs"))
        {
            var screensFlags = _tabsInitialised
                ? ImGuiTabItemFlags.None
                : ImGuiTabItemFlags.SetSelected;
            _tabsInitialised = true;

            if (ImGui.BeginTabItem((ImString)"Screens", flags: screensFlags))
            {
                DrawScreensTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem((ImString)"Settings"))
            {
                DrawSettingsTab();
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }

        ImGui.End();
    }

    private static void DrawScreensTab()
    {
        ImGui.SeparatorText((ImString)$"Active screens ({Instances.Count})###activescreens");

        Vehicle? host = Program.ControlledVehicle;
        bool canAdd = host is not null and not KittenEva;

        if (!canAdd) ImGui.BeginDisabled();
        PushGreenButton();
        if (ImGui.Button((ImString)"Add free screen") && canAdd)
        {
            Instances.Add(new Screen { Name = $"Screen {Instances.Count + 1}", HostVehicle = host });
            SelectedIndex = Instances.Count - 1;
        }
        PopButtonPalette();
        if (!canAdd) ImGui.EndDisabled();

        ImGui.SameLine();
        if (Selected is null) ImGui.BeginDisabled();
        if (ImGui.Button((ImString)"Duplicate") && Selected is { } src)
        {
            var copy = src.Clone();
            copy.FromPart = false;
            copy.HitOnly = false;
            copy.PartScreenMesh = null;
            copy.PartInstanceId = 0;
            Instances.Insert(SelectedIndex + 1, copy);
            SelectedIndex++;
        }
        if (Selected is null) ImGui.EndDisabled();

        if (!canAdd)
            ImGui.Text((ImString)(host is KittenEva
                ? "EVA: monitors cannot be placed on a suit"
                : "no controlled vehicle"));

        if (ImGui.BeginTable((ImString)"ScreenTable", 5,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
        {
            ImGui.TableSetupColumn((ImString)"Name");
            ImGui.TableSetupColumn((ImString)"Type");
            ImGui.TableSetupColumn((ImString)"Host");
            ImGui.TableSetupColumn((ImString)"State");
            ImGui.TableSetupColumn((ImString)"", ImGuiTableColumnFlags.WidthFixed, 72f);
            ImGui.TableHeadersRow();

            uint rowWash = ImGui.ColorConvertFloat4ToU32(NeonRowWash);

            int deleteAt = -1;
            for (int i = 0; i < Instances.Count; i++)
            {
                var s = Instances[i];
                ImGui.PushID(s.Id);
                ImGui.TableNextRow();

                if (s.Hovered)
                {
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, rowWash);
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, rowWash);
                    ImGui.PushStyleColor(ImGuiCol.Text, NeonGreen);
                }

                ImGui.TableNextColumn();
                string name = s.Name;
                if (!s.HitOnly && s.CurvatureDeg > 0)
                {
                    string ax = s.Bend switch
                    {
                        BendAxis.X => "X",
                        BendAxis.Both => "XY",
                        _ => "Y",
                    };
                    name += $" ~{ax}{(s.Convex ? " cvx" : " ccv")}";
                }
                ImGui.SetNextItemAllowOverlap();
                if (ImGui.Selectable((ImString)name, i == SelectedIndex,
                        ImGuiSelectableFlags.SpanAllColumns))
                    SelectedIndex = i;

                ImGui.TableNextColumn();
                ImGui.Text((ImString)(s.HitOnly ? "part"
                    : s.Anchor == AnchorMode.Billboard ? "billboard" : "anchored"));

                ImGui.TableNextColumn();
                ImGui.Text((ImString)(s.HostVehicle is { } hv ? hv.Id : "-"));

                ImGui.TableNextColumn();
                ImGui.Text((ImString)(s.Enabled ? "on" : "off"));

                ImGui.TableNextColumn();
                if (!s.FromPart)
                {
                    PushRedButton();
                    if (ImGui.Button((ImString)"Delete")) deleteAt = i;
                    PopButtonPalette();
                }

                if (s.Hovered) ImGui.PopStyleColor();

                ImGui.PopID();
            }

            ImGui.EndTable();

            if (deleteAt >= 0)
            {
                OnScreenRemoved(Instances[deleteAt]);
                Instances.RemoveAt(deleteAt);
                if (SelectedIndex >= Instances.Count) SelectedIndex = Instances.Count - 1;
                if (SelectedIndex < 0) SelectedIndex = 0;
            }
        }

        var sel = Selected;
        if (sel is null)
        {
            ImGui.Text((ImString)"no screens - Add free screen, or place a monitor part");
            return;
        }

        ImGui.SeparatorText((ImString)$"Editing: {sel.Name}");

        if (sel.HitOnly)
        {
            bool pen = sel.Enabled;
            if (ImGui.Checkbox((ImString)"Screen enabled", ref pen))
            {
                sel.Enabled = pen;
                if (!pen) OnScreenRemoved(sel);
            }

            bool pcap = sel.CaptureAllowed;
            if (ImGui.Checkbox((ImString)"Capture allowed", ref pcap)) sel.CaptureAllowed = pcap;

            bool plon = sel.LightOn;
            if (ImGui.Checkbox((ImString)"Light enabled", ref plon)) sel.LightOn = plon;

            float pli = sel.LightIntensity;
            if (NumberInputFree("Light intensity", ref pli, 0f, 0.02f, "%.2f"))
                sel.LightIntensity = pli;

            return;
        }

        bool en = sel.Enabled;
        if (ImGui.Checkbox((ImString)"Enabled", ref en)) sel.Enabled = en;

        if (!sel.FromPart)
        {
            if (ImGui.RadioButton((ImString)"Billboard", sel.Anchor == AnchorMode.Billboard))
                sel.Anchor = AnchorMode.Billboard;
            ImGui.SameLine();
            if (ImGui.RadioButton((ImString)"Anchor to part", sel.Anchor == AnchorMode.Part))
                sel.Anchor = AnchorMode.Part;

            if (sel.Anchor == AnchorMode.Part)
            {
                bool hide = HideSubParts;
                if (ImGui.Checkbox((ImString)"Hide subparts", ref hide)) HideSubParts = hide;

                Vehicle? hv = sel.HostVehicle;
                if (hv is null || hv.IsDisposed) ImGui.Text((ImString)"no host vehicle");
                else
                {
                    Part? anchored = sel.AnchorInstanceId == 0
                        ? FirstRootPart(hv)
                        : FindPartByInstanceId(hv, sel.AnchorInstanceId);

                    string preview = sel.AnchorInstanceId == 0
                        ? (anchored is null ? "(auto - no part)" : $"(auto) {PartLabel(anchored)}")
                        : (anchored is null ? "(missing part)" : PartLabel(anchored));

                    if (ImGui.BeginCombo((ImString)"Anchor part", (ImString)preview))
                    {
                        if (ImGui.Selectable((ImString)"(auto - first part)", sel.AnchorInstanceId == 0))
                            sel.AnchorInstanceId = 0;

                        foreach (Part p in hv.Parts.Parts)
                        {
                            ImGui.PushID((int)p.InstanceId);
                            if (ImGui.Selectable((ImString)PartLabel(p), sel.AnchorInstanceId == p.InstanceId))
                                sel.AnchorInstanceId = p.InstanceId;
                            ImGui.PopID();

                            if (HideSubParts) continue;
                            foreach (Part sub in p.SubParts)
                            {
                                ImGui.PushID((int)sub.InstanceId);
                                if (ImGui.Selectable((ImString)$"  {PartLabel(sub)}",
                                        sel.AnchorInstanceId == sub.InstanceId))
                                    sel.AnchorInstanceId = sub.InstanceId;
                                ImGui.PopID();
                            }
                        }
                        ImGui.EndCombo();
                    }
                }
            }
        }


        if (ImGui.TreeNode((ImString)"Transform"))
        {
            float w = sel.WidthMeters, h = sel.HeightMeters;
            if (NumberInput("Width (m)", ref w, 0.1f, 20f, 0.02f, "%.2f")) sel.WidthMeters = w;
            if (NumberInput("Height (m)", ref h, 0.1f, 20f, 0.02f, "%.2f")) sel.HeightMeters = h;

            float ox = sel.OffsetX, oy = sel.OffsetY, oz = sel.OffsetZ;
            if (NumberInput("Offset X", ref ox, -20f, 20f, 0.02f, "%.3f")) sel.OffsetX = ox;
            if (NumberInput("Offset Y", ref oy, -20f, 20f, 0.02f, "%.3f")) sel.OffsetY = oy;
            if (NumberInput("Offset Z", ref oz, -20f, 20f, 0.02f, "%.3f")) sel.OffsetZ = oz;

            float rx = sel.RotXDeg, ry = sel.RotYDeg, rz = sel.RotZDeg;
            if (NumberInput("Rot X", ref rx, -180f, 180f, 0.25f, "%.1f")) sel.RotXDeg = rx;
            if (NumberInput("Rot Y", ref ry, -180f, 180f, 0.25f, "%.1f")) sel.RotYDeg = ry;
            if (NumberInput("Rot Z", ref rz, -180f, 180f, 0.25f, "%.1f")) sel.RotZDeg = rz;

            PushRedButton();
            if (ImGui.Button((ImString)"Reset placement"))
            {
                sel.OffsetX = 0f; sel.OffsetY = 3f; sel.OffsetZ = 0f;
                sel.RotXDeg = sel.RotYDeg = sel.RotZDeg = 0f;
                sel.WidthMeters = 2f; sel.HeightMeters = 1.125f;
                sel.CurvatureDeg = 0; sel.Convex = false; sel.Bend = BendAxis.Y;
                sel.LightIntensity = 0.25f;
                sel.LightOn = true;
            }
            PopButtonPalette();

            ImGui.TreePop();
        }


        CollectMk1Pods(sel.HostVehicle);
        if (_pods.Count > 0)
        {
            if (ImGui.TreeNode((ImString)"IVA screen presets"))
            {
                int podIdx = ResolvePodIndex(sel);
                Part pod = _pods[podIdx];

                if (_pods.Count > 1)
                {
                    if (ImGui.BeginCombo((ImString)"Target pod", (ImString)PartLabel(pod)))
                    {
                        for (int i = 0; i < _pods.Count; i++)
                        {
                            ImGui.PushID(i);
                            if (ImGui.Selectable((ImString)PartLabel(_pods[i]), i == podIdx))
                                sel.IvaPodInstanceId = _pods[i].InstanceId;
                            ImGui.PopID();
                        }
                        ImGui.EndCombo();
                    }
                    ImGui.Text((ImString)$"{_pods.Count} Mk1 pods on this vessel");
                }
                else
                {
                    ImGui.Text((ImString)$"pod: {PartLabel(pod)}");
                }

                if (ImGui.Button((ImString)"left")) ApplyIva(sel, pod, IvaLeft);
                ImGui.SameLine();
                if (ImGui.Button((ImString)"right")) ApplyIva(sel, pod, IvaRight);
                ImGui.SameLine();
                if (ImGui.Button((ImString)"center")) ApplyIva(sel, pod, IvaCenter);

                if (ImGui.Button((ImString)"center ultra wide curved"))
                    ApplyIva(sel, pod, IvaCenterUltraWideCurved);

                ImGui.TreePop();
            }
        }

        if (!sel.HitOnly)
        {
            if (ImGui.TreeNode((ImString)"Curvature"))
            {
                if (ImGui.RadioButton((ImString)"Y axis", sel.Bend == BendAxis.Y))
                    sel.Bend = BendAxis.Y;
                ImGui.SameLine();
                if (ImGui.RadioButton((ImString)"X axis", sel.Bend == BendAxis.X))
                    sel.Bend = BendAxis.X;
                ImGui.SameLine();
                if (ImGui.RadioButton((ImString)"Both", sel.Bend == BendAxis.Both))
                {
                    sel.Bend = BendAxis.Both;
                    if (sel.CurvatureDeg > MaxArcBoth) sel.CurvatureDeg = MaxArcBoth;
                }

                ImGui.Text((ImString)(sel.Bend switch
                {
                    BendAxis.X => "bends across the height",
                    BendAxis.Both => "dome - bends across both",
                    _ => "bends across the width",
                }));

                int maxArc = MaxArcFor(sel.Bend);
                float cd = sel.CurvatureDeg;
                if (NumberInput("Arc (deg)", ref cd, 0f, maxArc, 0.5f, "%.0f"))
                    sel.CurvatureDeg = Math.Clamp((int)MathF.Round(cd), 0, maxArc);

                bool cvx = sel.Convex;
                if (ImGui.Checkbox((ImString)"Convex (centre toward you)", ref cvx)) sel.Convex = cvx;

                if (sel.CurvatureDeg > 0)
                {
                    float f = ChordFraction(sel.CurvatureDeg);
                    float cw = sel.Bend == BendAxis.X ? sel.WidthMeters : f * sel.WidthMeters;
                    float ch = sel.Bend == BendAxis.Y ? sel.HeightMeters : f * sel.HeightMeters;
                    ImGui.Text((ImString)$"chord {cw:F2} x {ch:F2} m");
                    ImGui.Text((ImString)(sel.Bend switch
                    {
                        BendAxis.X => $"arc height {sel.HeightMeters:F2} m",
                        BendAxis.Both => $"arc {sel.WidthMeters:F2} x {sel.HeightMeters:F2} m",
                        _ => $"arc width {sel.WidthMeters:F2} m",
                    }));
                    if (sel.Bend == BendAxis.Both)
                        ImGui.Text((ImString)$"capped at {MaxArcBoth} deg - past that the dome folds");
                }
                else
                {
                    ImGui.Text((ImString)"flat");
                }

                PushRedButton();
                if (ImGui.Button((ImString)"Reset curvature"))
                {
                    sel.CurvatureDeg = 0;
                    sel.Convex = false;
                    sel.Bend = BendAxis.Y;
                }
                PopButtonPalette();

                ImGui.TreePop();
            }
        }

        if (ImGui.TreeNode((ImString)"Light"))
        {
            bool le = LightEnabled;
            if (ImGui.Checkbox((ImString)"Emit lights", ref le)) LightEnabled = le;

            bool lon = sel.LightOn;
            if (ImGui.Checkbox((ImString)"Light enabled", ref lon)) sel.LightOn = lon;

            float li = sel.LightIntensity;
            if (NumberInputFree("Light intensity", ref li, 0f, 0.02f, "%.2f"))
                sel.LightIntensity = li;

            PushRedButton();
            if (ImGui.Button((ImString)"Reset light"))
            {
                LightEnabled = true;
                sel.LightOn = true;
                sel.LightIntensity = 0.25f;
            }
            PopButtonPalette();

            ImGui.TreePop();
        }
    }

    private static void DrawSettingsTab()
    {
        ImGui.SeparatorText((ImString)"Display");

        if (ImGui.RadioButton((ImString)"In-world screens", WorldOn))
            RequestDisplay?.Invoke(McDisplayMode.World);
        ImGui.SameLine();
        if (ImGui.RadioButton((ImString)"ImGui window", !WorldOn))
            RequestDisplay?.Invoke(McDisplayMode.Window);

        ImGui.SeparatorText((ImString)"Game output");

        bool playing = McDebug.Texture;
        if (ImGui.Button((ImString)(playing ? "Stop" : "Play")))
        {
            if (playing) McDebug.Texture = false;
            else RequestPlay?.Invoke();
        }
        ImGui.SameLine();
        ImGui.Text((ImString)(playing ? "running" : "stopped"));

        if (Game is not { } game)
        {
            ImGui.Text((ImString)"no session");
        }
        else
        {
            if (!_pendingInit)
            {
                _pendingW = game.Width;
                _pendingH = game.Height;
                _pendingInit = true;
            }

            int pw = _pendingW, ph = _pendingH;
            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderInt((ImString)"Width", ref pw,
                    McGameThread.MinWidth, McGameThread.MaxWidth)) _pendingW = pw;

            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderInt((ImString)"Height", ref ph,
                    McGameThread.MinHeight, McGameThread.MaxHeight)) _pendingH = ph;

            bool dirty = _pendingW != game.Width || _pendingH != game.Height;
            if (!dirty) ImGui.BeginDisabled();
            if (ImGui.Button((ImString)"Apply Resolution") && dirty)
                game.RequestResize(_pendingW, _pendingH);
            if (!dirty) ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.Button((ImString)"Default Resolution"))
            {
                _pendingW = McGameThread.DefaultWidth;
                _pendingH = McGameThread.DefaultHeight;
                game.RequestResize(_pendingW, _pendingH);
            }

            ImGui.Text((ImString)$"active {game.Width}x{game.Height}");

            int fps = game.TargetFps;
            ImGui.SetNextItemWidth(180f);
            if (ImGui.SliderInt((ImString)"FPS Limit", ref fps,
                    McGameThread.MinFps, McGameThread.MaxFps, (ImString)"%d"))
                game.TargetFps = fps;
        }

        float ls = (float)LookSensitivity;
        if (NumberInput("MC look sens", ref ls, 0.1f, 3.0f, 0.01f, "%.2f"))
            LookSensitivity = ls;

        ImGui.SeparatorText((ImString)"Global");

        bool interact = Interactive;
        if (ImGui.Checkbox((ImString)"Interactive", ref interact)) Interactive = interact;

        float cutoff = MaxRenderDistanceM;
        if (NumberInput("Render cutoff (m)", ref cutoff, 10f, 100000f, 5f, "%.0f"))
            MaxRenderDistanceM = cutoff;

        float sens = InputSensitivity;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.DragFloat((ImString)"slider sensitivity", ref sens, 0.01f, 0.01f, 10.0f,
                (ImString)"%.2f"))
            InputSensitivity = Math.Clamp(sens, 0.01f, 10.0f);
        ImGui.Text((ImString)"drag to adjust - Ctrl+click to type");

        int stride = LightSampleStride, every = LightSampleEvery;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.SliderInt((ImString)"Sample stride", ref stride, 1, 32)) LightSampleStride = stride;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.SliderInt((ImString)"Sample every N frames", ref every, 1, 30)) LightSampleEvery = every;

        float sm = LightSmoothing;
        if (NumberInput("Smoothing", ref sm, 0.01f, 1f, 0.01f, "%.2f")) LightSmoothing = sm;
    }

    // ================= render technique =================

    /// Three texture sources shared by every instance. Descriptor sets are
    /// per (source, frame) — never per instance.
    private sealed class ScreenRenderer : RenderTechnique
    {
        private const int Slots = 3;
        private const int FlatVerts = 6;

        private readonly DescriptorSetLayoutEx _setLayout;
        private readonly VkDescriptorSet[] _sets;
        private readonly VkDescriptorImageInfo[] _infos;
        private VkWriteDescriptorSet[] _writes;
        private readonly int _frames;
        private readonly BufferEx _flatPos, _flatUv;

        private readonly VkImageView[] _views = new VkImageView[Slots];
        private bool _dirty = true;
        private bool _built;

        public ScreenRenderer(Renderer r, IRenderPassInfo pass, int frames)
            : base("McWorldScreen", r, pass,
                   ModLibrary.Get<ShaderReference>(new[] { "UnlitMeshVert", "UnlitMeshFrag" }))
        {
            _frames = frames;
            var dev = r.Device;
            int total = Slots * frames;

            var poolSize = new VkDescriptorPoolSize
            {
                Type = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = total,
            };
            DescriptorPool = dev.CreateDescriptorPool(new DescriptorPoolEx.CreateInfo
            {
                MaxSets = total,
                PoolSizes = new Span<VkDescriptorPoolSize>(ref poolSize),
            }, null);
            dev.SetDebugName<DescriptorPoolEx>(DescriptorPool, "McWorldScreen_Pool");

            var binding = new VkDescriptorSetLayoutBinding
            {
                Binding = 0,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit,
            };
            _setLayout = dev.CreateDescriptorSetLayout(new DescriptorSetLayoutEx.CreateInfo
            {
                Bindings = new Span<VkDescriptorSetLayoutBinding>(ref binding),
            }, null);
            dev.SetDebugName<DescriptorSetLayoutEx>(_setLayout, "McWorldScreen_SetLayout");

            _sets = new VkDescriptorSet[total];
            dev.AllocateDescriptorSets(DescriptorPool, _setLayout, _sets);

            _infos = GC.AllocateArray<VkDescriptorImageInfo>(total, pinned: true);
            _writes = new VkWriteDescriptorSet[total];

            var setLayout = (VkDescriptorSetLayout)_setLayout;
            var pushRange = new VkPushConstantRange
            {
                StageFlags = VkShaderStageFlags.VertexBit,
                Offset = (ByteSize32)ByteSize.Zero,
                Size = (ByteSize32)ByteSize.Of<float4x4>(),
            };
            PipelineLayout = dev.CreatePipelineLayout(
                new ReadOnlySpan<VkDescriptorSetLayout>(ref setLayout),
                new ReadOnlySpan<VkPushConstantRange>(ref pushRange), null);
            dev.SetDebugName<VkPipelineLayout>(PipelineLayout, "McWorldScreen_PipelineLayout");

            // Unit quad in XY, +Z normal. Both the GL readback and the plates
            // are stored bottom-up, so geometric TOP (+Y) samples v = 1.
            Span<float3> pos = stackalloc float3[FlatVerts]
            {
                new float3(-0.5f,  0.5f, 0f),
                new float3( 0.5f,  0.5f, 0f),
                new float3( 0.5f, -0.5f, 0f),
                new float3(-0.5f,  0.5f, 0f),
                new float3( 0.5f, -0.5f, 0f),
                new float3(-0.5f, -0.5f, 0f),
            };
            Span<float2> uv = stackalloc float2[FlatVerts]
            {
                new float2(0f, 1f),
                new float2(1f, 1f),
                new float2(1f, 0f),
                new float2(0f, 1f),
                new float2(1f, 0f),
                new float2(0f, 0f),
            };

            _flatPos = CreateBuffer(r, "McWorldScreen flatPos", pos);
            _flatUv = CreateBuffer(r, "McWorldScreen flatUv", uv);
        }

        // Two single-attribute bindings, mirroring GizmosRenderer.MakeVertexInput.
        protected override VertexInput? MakeVertexInput() =>
            new VertexInput(2, 2)
                .AddAttributeBinding<float3>(0, 0, VkVertexInputRate.Vertex)
                .AddAttributeBinding<float2>(1, 1, VkVertexInputRate.Vertex);

        public void SetSource(int slot, VkImageView view)
        {
            if (_views[slot].Equals(view)) return;
            _views[slot] = view;
            _dirty = true;
        }

        public bool HasSource(int slot) => !_views[slot].IsNull();

        /// Rewrites descriptors only when a source actually changed.
        public bool FlushSources()
        {
            if (!_dirty && _built) return true;

            bool any = false;
            foreach (var v in _views) if (!v.IsNull()) { any = true; break; }
            if (!any) return false;

            // Descriptor writes must not touch sets the GPU may still read.
            Renderer.Device.WaitIdle();

            int n = 0;
            fixed (VkDescriptorImageInfo* p = _infos)
            {
                for (int slot = 0; slot < Slots; slot++)
                {
                    if (_views[slot].IsNull()) continue;
                    for (int f = 0; f < _frames; f++)
                    {
                        int idx = slot * _frames + f;
                        _infos[idx] = new VkDescriptorImageInfo
                        {
                            ImageView = _views[slot],
                            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
                            Sampler = Program.PointClampedSampler,
                        };
                        _writes[n++] = new VkWriteDescriptorSet
                        {
                            DescriptorType = VkDescriptorType.CombinedImageSampler,
                            DescriptorCount = 1,
                            DstSet = _sets[idx],
                            DstBinding = 0,
                            ImageInfo = p + idx,
                        };
                    }
                }
            }
            Renderer.Device.UpdateDescriptorSets(_writes.AsSpan(0, n), default);

            if (_built) Renderer.Device.DestroyPipeline(Pipeline, null);
            CreatePipeline(
                VkPrimitiveTopology.TriangleList,
                VkCullModeFlags.None,                       // double-sided
                VkFrontFace.CounterClockwise,
                VkPolygonMode.Fill,
                RenderingPresets.ReverseZDepthStencil.DepthTestWrite,
                Presets.BlendState.BlendColorAlpha,
                out Pipeline);
            _built = true;
            _dirty = false;
            return true;
        }

        /// Pipeline / descriptors / viewport only. Vertex buffers are per-instance
        /// because curvature and part geometry vary.
        public void Bind(CommandBuffer cmd, int frameIndex, int slot)
        {
            var set = _sets[slot * _frames + frameIndex];
            cmd.BindDescriptorSets<CommandBuffer>(VkPipelineBindPoint.Graphics, PipelineLayout, 0,
                new ReadOnlySpan<VkDescriptorSet>(ref set), default);
            cmd.BindPipeline<CommandBuffer>(VkPipelineBindPoint.Graphics, Pipeline);
            Program.SetViewport(cmd);
        }

        public void DrawInstance(CommandBuffer cmd, float4x4 mvp, CurvedMesh? mesh)
        {
            BufferEx pos = mesh?.Pos ?? _flatPos;
            BufferEx uv = mesh?.Uv ?? _flatUv;
            int count = mesh?.Verts ?? FlatVerts;

            cmd.BindVertexBuffer<BufferEx>(0, pos, ByteSize.Zero);
            cmd.BindVertexBuffer<BufferEx>(1, uv, ByteSize.Zero);
            cmd.PushConstants<float4x4>(PipelineLayout, VkShaderStageFlags.VertexBit, ByteSize.Zero, mvp);
            cmd.Draw<CommandBuffer>(count, 1, 0, 0);
        }

        protected override void OnRebuildFrameResources() { _built = false; _dirty = true; }

        public override void Dispose()
        {
            Renderer.Device.DestroyDescriptorSetLayout((VkDescriptorSetLayout)_setLayout, null);
            _flatPos.Dispose();
            _flatUv.Dispose();
            base.Dispose();
        }
    }

    private static BufferEx CreateBuffer<T>(Renderer r, string name, ReadOnlySpan<T> data)
        where T : unmanaged
    {
        var buf = r.Allocator.CreateBuffer(new BufferEx.CreateInfo
        {
            Name = name,
            BufferUsage = VkBufferUsageFlags.VertexBufferBit,
            BufferSize = ByteSize.Of<T>((ElementCount)data.Length),
            AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit
                                    | VkMemoryPropertyFlags.HostCoherentBit,
        });
        var mem = buf.Map<BufferEx>();
        data.CopyTo(mem.AsSpan<T>());
        mem.Unmap();
        return buf;
    }
}