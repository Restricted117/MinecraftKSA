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

/// World-space Minecraft panels. One Minecraft instance, many screens.
/// Screens are either part-driven (a placed McMonitor) or free-floating.
///
/// Render: postfix on SuperMeshRenderSystem.RenderTranslucencyPass.
/// Light:  postfix on Vehicle.OnPreRender (the render postfix is too late —
///         the light system has already gathered this frame's instances).
/// Input:  OnFrame, from the mod's OnAfterGui.
internal static unsafe class McWorldScreen
{
    public enum AnchorMode { Billboard, Part }

    public sealed class Screen
    {
        private static int _nextId = 1;
        public readonly int Id = _nextId++;

        public string Name = "Screen";
        public bool Enabled = true;
        public AnchorMode Anchor = AnchorMode.Part;

        /// Part-driven screens are owned by McMonitorPart, not the user.
        public bool FromPart;
        public uint PartInstanceId;
        public bool Seen;

        /// Empty + Anchor==Part means auto: first non-subpart of the vehicle.
        public string PartId = "";
        public float WidthMeters = 2.0f;
        public float HeightMeters = 1.125f;
        public float OffsetX = 0.0f;
        public float OffsetY = 3.0f;
        public float OffsetZ = 0.0f;
        public float RotXDeg = 0.0f;
        public float RotYDeg = 0.0f;
        public float RotZDeg = 0.0f;
        public float LightIntensity = 1.0f;

        public bool Hovered;
        public float HitT, U, V;

        public Screen Clone() => new Screen
        {
            Name = Name + " copy",
            Enabled = Enabled,
            Anchor = Anchor,
            PartId = PartId,
            WidthMeters = WidthMeters,
            HeightMeters = HeightMeters,
            OffsetX = OffsetX,
            OffsetY = OffsetY + 0.25f,
            OffsetZ = OffsetZ,
            RotXDeg = RotXDeg,
            RotYDeg = RotYDeg,
            RotZDeg = RotZDeg,
            LightIntensity = LightIntensity,
        };
    }

    public static readonly List<Screen> Instances = new();
    public static int SelectedIndex;

    public static Screen? Selected =>
        SelectedIndex >= 0 && SelectedIndex < Instances.Count ? Instances[SelectedIndex] : null;

    /// Called by McMonitorPart before it removes a screen.
    public static void OnScreenRemoved(Screen s)
    {
        if (_captured == s) Release();
        if (_hovered == s) _hovered = null;
    }

    // ================= global settings =================

    public static bool Interactive = true;
    public static bool HideSubParts = true;
    public static bool SettingsOpen = false;
    public static double LookSensitivity = 1.0;
    public static float InputSensitivity = 1.0f;

    public static bool LightEnabled = true;
    public static bool LightShadows = false;
    public static int LightSampleEvery = 6;
    public static int LightSampleStride = 8;
    public static float LightSmoothing = 0.15f;

    public static McGameThread? Game;
    public static Action? RequestPlay;

    public static bool Captured => _captured is not null;
    public static string Status { get; private set; } = "idle";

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

    private static McTexture? _plateNormal, _plateHover;

    private const string HarmonyId = "MinecraftKSA.WorldScreen";
    private static Harmony? _harmony;
    private static ScreenRenderer? _renderer;
    private static bool _subscribed;

    // ================= install =================

    public static void Install()
    {
        if (Instances.Count == 0) Instances.Add(new Screen());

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
            try
            {
                var win = Program.GetWindow();
                win.OnCursorPos -= OnCursorPos;
                win.OnMouseButton -= OnMouseButton;
                win.OnScroll -= OnScroll;
                win.OnFocus -= OnWindowFocus;
            }
            catch { }
            _subscribed = false;
        }

        Release();
        try
        {
            Program.GetRenderer().Device.WaitIdle();
            _renderer?.Dispose();
            _plateNormal?.Dispose();
            _plateHover?.Dispose();
        }
        catch (Exception ex) { McLog.Error("world screen dispose", ex); }
        _renderer = null;
        _plateNormal = null;
        _plateHover = null;
    }

    // ================= raw input (captured only) =================

    private static void OnCursorPos(GlfwWindow window, double2 pos)
    {
        if (_captured is null) { _haveLastCursor = false; return; }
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
        if (_captured is null || Game is not { } g) return;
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
        if (_captured is null || offset.Y == 0.0 || Game is not { } g) return;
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

    public static void PreRenderPostfix(Vehicle __instance, IViewport inViewport)
    {
        if (!LightEnabled || !WorldOn) return;
        if (__instance is null || __instance != Program.ControlledVehicle) return;
        if (inViewport is null || !inViewport.IsMain()) return;

        try
        {
            Camera cam = inViewport.GetCamera();
            if (cam is null) { _lightDebug = "light: no camera"; return; }

            bool playing = Playing;
            if (playing && !_avgValid) { _lightDebug = "light: no samples yet"; return; }
            float3 avg = playing ? _avgLinear : PlateAverage();
            float lum = 0.2126f * avg.X + 0.7152f * avg.Y + 0.0722f * avg.Z;
            if (playing && _avgValid && lum < 0.004f) { _lightDebug = "light: screen black"; return; }

            float peak = MathF.Max(avg.X, MathF.Max(avg.Y, avg.Z));
            float3 colour = peak > 1e-5f ? avg / peak : new float3(1f, 1f, 1f);

            int emitted = 0;
            foreach (var s in Instances)
            {
                if (!s.Enabled || s.LightIntensity <= 0f) continue;
                if (!TryComputeModelEgo(out float4x4 model, s, __instance, cam)) continue;
                if (EmitOne(inViewport, model, colour, s.LightIntensity)) emitted++;
            }
            _lightDebug = $"light: {emitted} lit, lum={lum:F3} rgb=({colour.X:F2},{colour.Y:F2},{colour.Z:F2})";
        }
        catch (Exception ex)
        {
            _lightDebug = "light: FAILED (see log)";
            McLog.Error("world screen lights", ex);
            LightEnabled = false;
        }
    }

    private static bool EmitOne(IViewport viewport, float4x4 model, float3 colour, float intensity)
    {
        float3 ax = new float3(model.M11, model.M12, model.M13);
        float3 ay = new float3(model.M21, model.M22, model.M23);
        float3 az = new float3(model.M31, model.M32, model.M33);
        float3 c = new float3(model.M41, model.M42, model.M43);

        float w = MathF.Sqrt(float3.Dot(ax, ax));
        float h = MathF.Sqrt(float3.Dot(ay, ay));
        float nl = MathF.Sqrt(float3.Dot(az, az));
        if (nl < 1e-6f || w < 1e-4f || h < 1e-4f) return false;
        float3 n = az / nl;

        float radius = MathF.Max(w, h) * 2f;
        float3 pos = c + n * (0.05f + 0.25f * MathF.Min(w, h));

        var flags = LightShadows
            ? (ELightFlags.CastsShadows | ELightFlags.SoftShadows)
            : (ELightFlags)0;

        Program.LightSystem.CreateLightInstance(
            Light.CreatePointLight(new double3(pos.X, pos.Y, pos.Z), radius, colour, intensity, flags),
            viewport);
        return true;
    }

    // ================= per-frame =================

    public static void OnFrame()
    {
        try { McMonitorPart.Sync(Program.ControlledVehicle); }
        catch (Exception ex) { McLog.Error("monitor part sync", ex); }

        try { TickInteraction(); }
        catch (Exception ex) { McLog.Error("world screen input", ex); }

        try { DrawSettingsWindow(); }
        catch (Exception ex) { McLog.Error("world screen settings", ex); }
    }

    private static void TickInteraction()
    {
        foreach (var s in Instances) s.Hovered = false;
        _hovered = null;

        if (!WorldOn) { Status = "window mode"; Release(); return; }
        if (!Interactive) { Status = "interaction off"; Release(); return; }

        Vehicle? veh = Program.ControlledVehicle;
        if (veh is null) { Status = "no controlled vehicle"; Release(); return; }
        Camera cam = Program.GetCamera();
        if (cam is null) { Status = "no camera"; Release(); return; }

        var io = ImGui.GetIO();

        Screen? best = null;
        float bestT = float.MaxValue, bestU = 0f, bestV = 0f;
        foreach (var s in Instances)
        {
            if (!s.Enabled) continue;
            if (!TryComputeModelEgo(out float4x4 model, s, veh, cam)) continue;
            if (!TryHit(model, cam, io.MousePos, out float u, out float v, out float t)) continue;
            if (t >= bestT) continue;
            best = s; bestT = t; bestU = u; bestV = v;
        }

        if (best is not null)
        {
            best.Hovered = true; best.HitT = bestT; best.U = bestU; best.V = bestV;
            _hovered = best;
            if (!_loggedHit)
            {
                _loggedHit = true;
                McLog.Line($"world screen hit '{best.Name}' uv=({bestU:F3},{bestV:F3}) t={bestT:F1}");
            }
        }

        bool hit = best is not null;
        _rayDebug = hit
            ? $"'{best!.Name}' t={bestT:F1}m uv=({bestU:F3},{bestV:F3}) HIT"
            : "no panel under cursor";

        if (!Playing)
        {
            Release();
            bool over = hit && !io.WantCaptureMouse && McPanelTexture.HitButton(bestU, bestV);
            if (over && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                McLog.Line($"Play clicked on '{best!.Name}'; RequestPlay={(RequestPlay is null ? "NULL" : "ok")}");
                RequestPlay?.Invoke();
                Status = "starting";
                return;
            }
            if (hit && !io.WantCaptureMouse) ImGui.SetNextFrameWantCaptureMouse(true);
            Status = over ? "Play Minecraft" : (hit ? "hovering plate" : "idle - aim at a plate");
            return;
        }

        var game = Game!;
        bool gameGrab = game.GameGrabbed;

        if (_captured is not null)
        {
            ForwardKeys(game);
            ImGui.SetNextFrameWantCaptureKeyboard(true);
            ImGui.SetNextFrameWantCaptureMouse(true);
            if (ImGui.IsKeyPressed(ImGuiKey.Escape) || !gameGrab) Release();
            Status = $"captured '{_captured?.Name}' - Esc to release";
            return;
        }

        if (!hit) { Status = "no panel under cursor"; return; }
        if (io.WantCaptureMouse) { Status = "ImGui owns the mouse"; return; }

        game.Enqueue(new McInput(McInput.Cursor, 0, 0, bestU * _texW, (1f - bestV) * _texH));

        if (gameGrab && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Engage(best!);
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
        ImGui.SetNextFrameWantCaptureMouse(true);
        ImGui.SetNextFrameWantCaptureKeyboard(true);
        Status = gameGrab ? $"'{best!.Name}' - click to capture" : "menu - clicks go to GUI";
    }

    private static void ForwardKeys(McGameThread game)
    {
        foreach (var (imKey, glfwKey) in McKeyMap.Pairs)
        {
            if (ImGui.IsKeyPressed(imKey))
                game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
            if (ImGui.IsKeyReleased(imKey))
                game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
        }
    }

    private static bool TryHit(float4x4 model, Camera cam, float2 mouse,
                               out float u, out float v, out float t)
    {
        u = v = 0f; t = 0f;

        var vp = ImGui.GetMainViewport();
        float2 pos = vp.Pos, size = vp.Size;
        if (size.X < 1f || size.Y < 1f) return false;

        float nx = (mouse.X - pos.X) / size.X * 2f - 1f;
        float ny = (mouse.Y - pos.Y) / size.Y * 2f - 1f;
        if (nx < -1f || nx > 1f || ny < -1f || ny > 1f) return false;

        if (!float4x4.Invert(cam.MVP.viewProjection, out float4x4 invVP)) return false;

        // Ego space is camera-centred: origin is (0,0,0). Sample a MID depth —
        // NDC z=0 is the far plane, at infinity in reverse-Z, so W collapses.
        float4 h = float4.Transform(new float4(nx, ny, 0.5f, 1f), invVP);
        if (MathF.Abs(h.W) < 1e-12f) return false;

        float3 p = h.XYZ / h.W;
        float pl = MathF.Sqrt(float3.Dot(p, p));
        if (pl < 1e-9f) return false;
        float3 dir = p / pl;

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

    // ================= cursor ownership =================

    private static void Engage(Screen s)
    {
        if (_captured == s) return;
        _captured = s;
        _haveLastCursor = false;
        ApplyCursor(true);
        McLog.Line($"world screen captured '{s.Name}'");
    }

    private static void Release()
    {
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
        Vehicle? veh = Program.ControlledVehicle;
        if (veh is null) return;
        Camera cam = viewport.GetCamera();
        if (cam is null) return;

        var target = viewport.OffscreenTarget;
        if (target?.ColorAttachment is not { } colorImage ||
            target.DepthAttachment is not { } depthImage) return;

        _plateNormal ??= new McTexture();
        if (!_plateNormal.Valid)
            _plateNormal.Upload(McPanelTexture.Normal, McPanelTexture.Width, McPanelTexture.Height);
        _plateHover ??= new McTexture();
        if (!_plateHover.Valid)
            _plateHover.Upload(McPanelTexture.Hover, McPanelTexture.Width, McPanelTexture.Height);
        if (!_plateNormal.Valid || !_plateHover.Valid) return;

        var r = Program.GetRenderer();
        _renderer ??= new ScreenRenderer(r, target, r.MaxFramesInFlight);

        _renderer.SetSource(SlotGame, Playing ? _textureView : default);
        _renderer.SetSource(SlotPlate, _plateNormal.View);
        _renderer.SetSource(SlotPlateHover, _plateHover.View);
        if (!_renderer.FlushSources()) return;

        bool playing = Playing;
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
                if (!TryComputeModelEgo(out float4x4 model, s, veh, cam)) continue;

                int slot = playing ? SlotGame : (s.Hovered ? SlotPlateHover : SlotPlate);
                if (!_renderer.HasSource(slot)) continue;

                if (slot != lastSlot)
                {
                    _renderer.Bind(cmd, frameIndex, slot);
                    lastSlot = slot;
                }
                _renderer.DrawInstance(cmd, model * vp);
            }
        }
        finally { cmd.EndRendering(); }
    }

    // ================= placement =================

    private static bool TryComputeModelEgo(out float4x4 model, Screen s, Vehicle veh, Camera cam)
    {
        model = float4x4.Identity;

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
                : (string.IsNullOrEmpty(s.PartId) ? FirstRootPart(veh) : FindPartByName(veh, s.PartId));
            if (part is null) return false;

            double4x4 vehMat = veh.GetMatrixAsmb2Ego(cam);
            double3 partPos = part.PositionEgo(in vehMat);
            doubleQuat partRot = part.Asmb2Ego(veh.Asmb2Ego);

            float4x4 partEgo =
                float4x4.CreateFromQuaternion(floatQuat.Pack(in partRot)) *
                float4x4.CreateTranslation(float3.Pack(in partPos));

            model = scale * userRot * userTrans * partEgo;
            return true;
        }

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

    /// Part.Id is the template id and repeats across instances; InstanceId is unique.
    private static Part? FindPartByInstanceId(Vehicle veh, uint instanceId)
    {
        foreach (Part p in veh.Parts.Parts)
            if (p.InstanceId == instanceId) return p;
        return null;
    }

    private static Part? FirstRootPart(Vehicle veh)
    {
        foreach (Part p in veh.Parts.Parts)
            if (!p.IsSubPart) return p;
        return null;
    }

    private static Part? FindPartByName(Vehicle veh, string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        foreach (Part p in veh.Parts.Parts)
        {
            if (p.Id == id) return p;
            foreach (Part sub in p.SubParts)
                if (sub.Id == id) return sub;
        }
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

    public static void DrawSettingsWindow()
    {
        if (!SettingsOpen) return;

        ImGui.SetNextWindowSize(new float2(440, 820), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin((ImString)"Minecraft World Screens", ref SettingsOpen, ImGuiWindowFlags.None))
        { ImGui.End(); return; }

        ImGui.Text((ImString)(WorldOn ? (Playing ? "mode: World - playing" : "mode: World - plates")
                                      : "mode: Window"));
        ImGui.Text((ImString)Status);
        ImGui.Text((ImString)_rayDebug);
        ImGui.Text((ImString)_lightDebug);

        ImGui.Separator();

        bool follow = McMonitorPart.FollowParts;
        if (ImGui.Checkbox((ImString)"Screens follow monitor parts", ref follow))
            McMonitorPart.FollowParts = follow;

        ImGui.Text((ImString)$"Screens ({Instances.Count})");

        if (ImGui.Button((ImString)"Add free screen"))
        {
            Instances.Add(new Screen { Name = $"Screen {Instances.Count + 1}" });
            SelectedIndex = Instances.Count - 1;
        }
        ImGui.SameLine();
        if (Selected is null) ImGui.BeginDisabled();
        if (ImGui.Button((ImString)"Duplicate") && Selected is { } src)
        {
            var copy = src.Clone();
            copy.FromPart = false;
            copy.PartInstanceId = 0;
            Instances.Insert(SelectedIndex + 1, copy);
            SelectedIndex++;
        }
        if (Selected is null) ImGui.EndDisabled();

        ImGui.Separator();

        int deleteAt = -1;
        float deleteCol = MathF.Max(140f, ImGui.GetWindowWidth() - 80f);
        for (int i = 0; i < Instances.Count; i++)
        {
            var s = Instances[i];
            ImGui.PushID(s.Id);

            string label = s.FromPart ? $"{s.Name} [part]" : s.Name;
            if (!s.Enabled) label += " (off)";
            if (s.Hovered) label += " *";

            float2? labelSize = new float2(ImGui.CalcTextSize((ImString)label).X, 0f);
            ImGui.SetNextItemAllowOverlap();
            if (ImGui.Selectable((ImString)label, i == SelectedIndex, size: labelSize))
                SelectedIndex = i;

            // Part-driven screens are deleted by deleting the part.
            if (!s.FromPart)
            {
                ImGui.SameLine(deleteCol);
                if (ImGui.Button((ImString)"Delete")) deleteAt = i;
            }

            ImGui.PopID();
        }

        if (deleteAt >= 0)
        {
            OnScreenRemoved(Instances[deleteAt]);
            Instances.RemoveAt(deleteAt);
            if (SelectedIndex >= Instances.Count) SelectedIndex = Instances.Count - 1;
            if (SelectedIndex < 0) SelectedIndex = 0;
        }

        var sel = Selected;
        if (sel is null)
        {
            ImGui.Separator();
            ImGui.Text((ImString)"no screens");
            ImGui.End();
            return;
        }

        ImGui.Separator();
        ImGui.Text((ImString)$"Editing: {sel.Name}");

        bool en = sel.Enabled;
        if (ImGui.Checkbox((ImString)"Enabled", ref en)) sel.Enabled = en;

        // A part-driven screen is anchored to its part by definition.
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

                Vehicle? veh = Program.ControlledVehicle;
                if (veh is null) ImGui.Text((ImString)"no controlled vehicle");
                else
                {
                    Part? auto = FirstRootPart(veh);
                    string preview = string.IsNullOrEmpty(sel.PartId)
                        ? (auto is null ? "(auto - no part)" : $"(auto) {auto.Id}")
                        : sel.PartId;

                    if (ImGui.BeginCombo((ImString)"Anchor part", (ImString)preview))
                    {
                        if (ImGui.Selectable((ImString)"(auto - first part)",
                                string.IsNullOrEmpty(sel.PartId)))
                            sel.PartId = "";

                        foreach (Part p in veh.Parts.Parts)
                        {
                            if (ImGui.Selectable((ImString)p.Id, sel.PartId == p.Id)) sel.PartId = p.Id;
                            if (!HideSubParts)
                                foreach (Part sub in p.SubParts)
                                    if (ImGui.Selectable((ImString)$"  {sub.Id}", sel.PartId == sub.Id))
                                        sel.PartId = sub.Id;
                        }
                        ImGui.EndCombo();
                    }
                }
            }
        }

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

        float li = sel.LightIntensity;
        if (NumberInputFree("Light intensity", ref li, 0f, 0.02f, "%.2f")) sel.LightIntensity = li;

        ImGui.Separator();
        ImGui.Text((ImString)"Global");

        bool interact = Interactive;
        if (ImGui.Checkbox((ImString)"Interactive", ref interact)) Interactive = interact;

        bool le = LightEnabled;
        if (ImGui.Checkbox((ImString)"Emit lights", ref le)) LightEnabled = le;
        ImGui.SameLine();
        bool sh = LightShadows;
        if (ImGui.Checkbox((ImString)"Cast shadows", ref sh)) LightShadows = sh;

        float sens = InputSensitivity;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.DragFloat((ImString)"Input sensitivity", ref sens, 0.01f, 0.01f, 10.0f,
                (ImString)"%.2f"))
            InputSensitivity = Math.Clamp(sens, 0.01f, 10.0f);

        float ls = (float)LookSensitivity;
        if (NumberInput("Look sens", ref ls, 0.1f, 3.0f, 0.01f, "%.2f")) LookSensitivity = ls;

        int stride = LightSampleStride, every = LightSampleEvery;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.SliderInt((ImString)"Sample stride", ref stride, 1, 32)) LightSampleStride = stride;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.SliderInt((ImString)"Sample every N frames", ref every, 1, 30)) LightSampleEvery = every;

        float sm = LightSmoothing;
        if (NumberInput("Smoothing", ref sm, 0.01f, 1f, 0.01f, "%.2f")) LightSmoothing = sm;

        ImGui.End();
    }

    // ================= render technique =================

    private sealed class ScreenRenderer : RenderTechnique
    {
        private const int Slots = 3;
        private const int Verts = 6;

        private readonly DescriptorSetLayoutEx _setLayout;
        private readonly VkDescriptorSet[] _sets;
        private readonly VkDescriptorImageInfo[] _infos;
        private VkWriteDescriptorSet[] _writes;
        private readonly int _frames;
        private readonly BufferEx _posBuf, _uvBuf;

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

            Span<float3> pos = stackalloc float3[Verts]
            {
                new float3(-0.5f,  0.5f, 0f),
                new float3( 0.5f,  0.5f, 0f),
                new float3( 0.5f, -0.5f, 0f),
                new float3(-0.5f,  0.5f, 0f),
                new float3( 0.5f, -0.5f, 0f),
                new float3(-0.5f, -0.5f, 0f),
            };
            Span<float2> uv = stackalloc float2[Verts]
            {
                new float2(0f, 1f),
                new float2(1f, 1f),
                new float2(1f, 0f),
                new float2(0f, 1f),
                new float2(1f, 0f),
                new float2(0f, 0f),
            };

            _posBuf = CreateBuffer(r, "McWorldScreen pos", pos);
            _uvBuf = CreateBuffer(r, "McWorldScreen uv", uv);
        }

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

        public bool FlushSources()
        {
            if (!_dirty && _built) return true;

            bool any = false;
            foreach (var v in _views) if (!v.IsNull()) { any = true; break; }
            if (!any) return false;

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
                VkCullModeFlags.None,
                VkFrontFace.CounterClockwise,
                VkPolygonMode.Fill,
                RenderingPresets.ReverseZDepthStencil.DepthTestWrite,
                Presets.BlendState.BlendColorAlpha,
                out Pipeline);
            _built = true;
            _dirty = false;
            return true;
        }

        public void Bind(CommandBuffer cmd, int frameIndex, int slot)
        {
            var set = _sets[slot * _frames + frameIndex];
            cmd.BindDescriptorSets<CommandBuffer>(VkPipelineBindPoint.Graphics, PipelineLayout, 0,
                new ReadOnlySpan<VkDescriptorSet>(ref set), default);
            cmd.BindPipeline<CommandBuffer>(VkPipelineBindPoint.Graphics, Pipeline);
            Program.SetViewport(cmd);
            cmd.BindVertexBuffer<BufferEx>(0, _posBuf, ByteSize.Zero);
            cmd.BindVertexBuffer<BufferEx>(1, _uvBuf, ByteSize.Zero);
        }

        public void DrawInstance(CommandBuffer cmd, float4x4 mvp)
        {
            cmd.PushConstants<float4x4>(PipelineLayout, VkShaderStageFlags.VertexBit, ByteSize.Zero, mvp);
            cmd.Draw<CommandBuffer>(Verts, 1, 0, 0);
        }

        protected override void OnRebuildFrameResources() { _built = false; _dirty = true; }

        public override void Dispose()
        {
            Renderer.Device.DestroyDescriptorSetLayout((VkDescriptorSetLayout)_setLayout, null);
            _posBuf.Dispose();
            _uvBuf.Dispose();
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