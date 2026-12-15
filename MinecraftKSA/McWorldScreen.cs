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
using RenderCore;
using RenderCore.Systems;

namespace MinecraftKSA;

/// World-space Minecraft panel. Renders whenever Display == World: the live
/// game frame while playing, otherwise the green plate with the Play button
/// ON the quad.
///
/// Render: Harmony postfix on SuperMeshRenderSystem.RenderTranslucencyPass,
///         after atmosphere/clouds/ocean and before the MSAA resolve / bloom.
/// Input:  OnFrame, called from the mod's OnAfterGui (main thread, live ImGui frame).
/// Shaders: KSA's stock UnlitMesh pair, so no mod shader assets are needed.
internal static unsafe class McWorldScreen
{
    public enum AnchorMode { Billboard, Part }

    // ================= settings =================

    public static bool Interactive = true;
    public static AnchorMode Anchor = AnchorMode.Billboard;
    public static string PartId = "";
    public static float WidthMeters = 2.0f;
    public static float HeightMeters = 1.125f;
    public static float OffsetX = 0.0f;
    public static float OffsetY = 3.0f;
    public static float OffsetZ = 0.0f;
    public static float RotXDeg = 0.0f;
    public static float RotYDeg = 0.0f;
    public static float RotZDeg = 0.0f;
    public static bool SettingsOpen = false;
    public static bool HideSubParts = true;
    public static double LookSensitivity = 1.0;

    /// Multiplier on every placement field's drag speed.
    public static float InputSensitivity = 1.0f;

    /// Set by the mod on session start; survives texture on/off.
    public static McGameThread? Game;

    /// Set by the mod: the plate's Play button calls this.
    public static Action? RequestPlay;

    public static bool Captured => _captured;
    public static bool Hovering => _hovering;
    public static string Status { get; private set; } = "idle";

    // ================= texture bridge =================

    private static VkImageView _textureView;
    private static int _texW = 854, _texH = 480;

    public static void Publish(VkImageView view, int w, int h)
    {
        _textureView = view;
        _texW = Math.Max(1, w);
        _texH = Math.Max(1, h);
    }

    public static void ClearTexture() => _textureView = default;

    private static bool WorldOn => McDebug.Display == McDisplayMode.World;

    private static bool Playing =>
        McDebug.Texture && Game is { Ready: true, Quit: false } && !_textureView.IsNull();

    // ================= state =================

    private static bool _captured, _cursorOwned, _hovering;
    private static bool _haveLastCursor, _loggedHit;
    private static double2 _lastCursor;
    private static string _rayDebug = "";

    private static McTexture? _plate;
    private static bool _plateHover, _plateDirty = true;

    private const string HarmonyId = "MinecraftKSA.WorldScreen";
    private static Harmony? _harmony;
    private static ScreenRenderer? _renderer;
    private static VkImageView _boundView;
    private static bool _subscribed;

    // ================= install =================

    public static void Install()
    {
        try
        {
            var target = typeof(SuperMeshRenderSystem).GetMethod(
                "RenderTranslucencyPass",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var post = typeof(McWorldScreen).GetMethod(nameof(Postfix),
                BindingFlags.Static | BindingFlags.Public);

            if (target is null || post is null)
            {
                McLog.Line("RenderTranslucencyPass not found; world screen disabled");
                return;
            }
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(target, postfix: new HarmonyMethod(post));
            McLog.Line("world screen hook installed (RenderTranslucencyPass)");
        }
        catch (Exception ex) { McLog.Error("world screen install", ex); }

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
            _plate?.Dispose();
        }
        catch (Exception ex) { McLog.Error("world screen dispose", ex); }
        _renderer = null;
        _plate = null;
        _plateDirty = true;
        _boundView = default;
    }

    // ================= raw input (captured only) =================

    private static void OnCursorPos(GlfwWindow window, double2 pos)
    {
        if (!_captured) { _haveLastCursor = false; return; }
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
        if (!_captured || Game is not { } g) return;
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
        if (!_captured || offset.Y == 0.0 || Game is not { } g) return;
        g.Enqueue(new McInput(McInput.Scroll, 0, 0, offset.Y));
    }

    private static void OnWindowFocus(GlfwWindow window, GlfwFocusEvent focusEvent)
    {
        if (focusEvent == GlfwFocusEvent.LostFocus) Release();
    }

    // ================= per-frame =================

    public static void OnFrame()
    {
        try { TickInteraction(); }
        catch (Exception ex) { McLog.Error("world screen input", ex); }

        try { DrawSettingsWindow(); }
        catch (Exception ex) { McLog.Error("world screen settings", ex); }
    }

    private static void TickInteraction()
    {
        if (!WorldOn) { Status = "window mode"; _hovering = false; Release(); return; }
        if (!Interactive) { Status = "interaction off"; _hovering = false; Release(); return; }

        Vehicle? veh = Program.ControlledVehicle;
        if (veh is null) { Status = "no controlled vehicle"; _hovering = false; Release(); return; }
        Camera cam = Program.GetCamera();
        if (cam is null) { Status = "no camera"; _hovering = false; Release(); return; }
        if (!TryComputeModelEgo(out float4x4 model, veh, cam))
        { Status = "anchor not found"; _hovering = false; Release(); return; }

        var io = ImGui.GetIO();

        // Local copy: Release() must never be able to clobber the hit test.
        bool hit = TryHit(model, cam, io.MousePos, out float u, out float v);
        _hovering = hit;

        if (hit && !_loggedHit)
        {
            _loggedHit = true;
            McLog.Line($"world screen hit uv=({u:F3},{v:F3})");
        }

        // ---- stopped: the green plate's Play button ------------------------
        if (!Playing)
        {
            Release();

            bool over = hit && !io.WantCaptureMouse && McPanelTexture.HitButton(u, v);
            if (over != _plateHover) { _plateHover = over; _plateDirty = true; }

            if (over && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _plateHover = false;
                _plateDirty = true;
                McLog.Line($"Play clicked; RequestPlay={(RequestPlay is null ? "NULL" : "ok")}");
                RequestPlay?.Invoke();
                Status = "starting";
                return;
            }

            if (hit && !io.WantCaptureMouse) ImGui.SetNextFrameWantCaptureMouse(true);
            Status = over ? "Play Minecraft" : (hit ? "hovering plate" : "idle - aim at plate");
            return;
        }

        var game = Game!;
        bool gameGrab = game.GameGrabbed;

        if (_captured)
        {
            ForwardKeys(game);
            ImGui.SetNextFrameWantCaptureKeyboard(true);
            ImGui.SetNextFrameWantCaptureMouse(true);
            if (ImGui.IsKeyPressed(ImGuiKey.Escape) || !gameGrab) Release();
            Status = "captured - Esc to release";
            return;
        }

        if (!hit) { Status = "ray misses panel"; return; }
        if (io.WantCaptureMouse) { Status = "ImGui owns the mouse"; return; }

        // Absolute cursor for the game's GUI. v is bottom-up, game space top-down.
        game.Enqueue(new McInput(McInput.Cursor, 0, 0, u * _texW, (1f - v) * _texH));

        // Only capture during gameplay. With a menu open the click belongs to
        // the GUI — capturing there would hide the cursor mid-menu.
        if (gameGrab && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Engage();
            Status = "captured";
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
        Status = gameGrab ? "hovering - click to capture" : "menu - clicks go to GUI";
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

    /// Mouse ray vs the quad plane, in ego space. UV in [0,1], v = 1 at the top.
    private static bool TryHit(float4x4 model, Camera cam, float2 mouse, out float u, out float v)
    {
        u = v = 0f;

        // Same coordinate space as io.MousePos, so DPI can't skew the mapping.
        var vp = ImGui.GetMainViewport();
        float2 pos = vp.Pos, size = vp.Size;
        if (size.X < 1f || size.Y < 1f) { _rayDebug = "viewport size zero"; return false; }

        // Vulkan clip Y is down, ImGui Y is down — no flip.
        float nx = (mouse.X - pos.X) / size.X * 2f - 1f;
        float ny = (mouse.Y - pos.Y) / size.Y * 2f - 1f;
        if (nx < -1f || nx > 1f || ny < -1f || ny > 1f)
        { _rayDebug = $"mouse outside viewport ndc=({nx:F2},{ny:F2})"; return false; }

        if (!float4x4.Invert(cam.MVP.viewProjection, out float4x4 invVP))
        { _rayDebug = "viewProjection not invertible"; return false; }

        // Ego space is camera-centred: origin is (0,0,0). Sample a MID depth —
        // NDC z=0 is the far plane, at infinity in a reverse-Z infinite
        // projection, so its homogeneous W collapses to ~0.
        float4 h = float4.Transform(new float4(nx, ny, 0.5f, 1f), invVP);
        if (MathF.Abs(h.W) < 1e-12f) { _rayDebug = $"unproject W≈0 ({h.W:E2})"; return false; }

        float3 p = h.XYZ / h.W;
        float pl = MathF.Sqrt(float3.Dot(p, p));
        if (pl < 1e-9f) { _rayDebug = "degenerate ray"; return false; }
        float3 dir = p / pl;

        float3 ax = new float3(model.M11, model.M12, model.M13);
        float3 ay = new float3(model.M21, model.M22, model.M23);
        float3 az = new float3(model.M31, model.M32, model.M33);
        float3 c = new float3(model.M41, model.M42, model.M43);

        float nl = MathF.Sqrt(float3.Dot(az, az));
        if (nl < 1e-9f) { _rayDebug = "zero normal"; return false; }
        float3 n = az / nl;

        float denom = float3.Dot(dir, n);
        if (MathF.Abs(denom) < 1e-6f) { _rayDebug = $"edge-on denom={denom:E2}"; return false; }

        // Origin is zero, so (c - origin) · n is just c · n.
        float t = float3.Dot(c, n) / denom;
        if (t <= 0f) { _rayDebug = $"behind camera t={t:F2}"; return false; }

        float3 rel = dir * t - c;
        float xx = float3.Dot(ax, ax), yy = float3.Dot(ay, ay);
        if (xx < 1e-12f || yy < 1e-12f) { _rayDebug = "zero scale"; return false; }

        u = float3.Dot(rel, ax) / xx + 0.5f;
        v = float3.Dot(rel, ay) / yy + 0.5f;

        bool inside = u >= 0f && u <= 1f && v >= 0f && v <= 1f;
        _rayDebug = $"t={t:F1}m uv=({u:F3},{v:F3}) {(inside ? "HIT" : "outside quad")}";
        return inside;
    }

    // ================= cursor ownership =================

    private static void Engage()
    {
        if (_captured) return;
        _captured = true;
        _haveLastCursor = false;
        ApplyCursor(true);
        McLog.Line("world screen captured");
    }

    private static void Release()
    {
        // Capture/cursor only. _hovering is owned by TickInteraction.
        if (!_captured) { ApplyCursor(false); return; }
        _captured = false;
        _haveLastCursor = false;
        ApplyCursor(false);
        McLog.Line("world screen released");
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
            McDebug.Display = McDisplayMode.Window;   // don't spam the render loop
        }
    }

    private static void Draw(CommandBuffer cmd, IViewport viewport)
    {
        Vehicle? veh = Program.ControlledVehicle;
        if (veh is null) return;
        Camera cam = viewport.GetCamera();
        if (cam is null) return;
        if (!TryComputeModelEgo(out float4x4 model, veh, cam)) return;

        // Live game frame, or the green Play plate.
        VkImageView view;
        if (Playing)
        {
            view = _textureView;
        }
        else
        {
            _plate ??= new McTexture();
            if (_plateDirty || !_plate.Valid)
            {
                _plate.Upload(_plateHover ? McPanelTexture.Hover : McPanelTexture.Normal,
                              McPanelTexture.Width, McPanelTexture.Height);
                _plateDirty = false;
            }
            if (!_plate.Valid) return;
            view = _plate.View;
        }
        if (view.IsNull()) return;

        // Row-vector convention: A * B applies A then B.
        float4x4 mvp = model * cam.MVP.viewProjection;

        var target = viewport.OffscreenTarget;
        if (target?.ColorAttachment is not { } colorImage ||
            target.DepthAttachment is not { } depthImage) return;

        var r = Program.GetRenderer();
        _renderer ??= new ScreenRenderer(r, target, r.MaxFramesInFlight);

        if (!view.Equals(_boundView))
        {
            // Rewriting descriptors that may still be in flight is illegal.
            r.Device.WaitIdle();
            _renderer.SetImage(view);
            _renderer.Build();
            _boundView = view;
        }

        // RenderTranslucencyPass closes its own scope, so reopen one. Declare
        // WRITE access: the named state becomes the next barrier's source, and
        // the next consumer is the MSAA resolve / bloom compute.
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

        cmd.BeginRendering(in info);
        try { _renderer.Render(cmd, Program.Instance.ResourceFrameIndex, mvp); }
        finally { cmd.EndRendering(); }
    }

    // ================= placement =================

    private static bool TryComputeModelEgo(out float4x4 model, Vehicle veh, Camera cam)
    {
        model = float4x4.Identity;

        float4x4 scale = float4x4.CreateScale(WidthMeters, HeightMeters, 1f);
        const float d2r = MathF.PI / 180f;
        float4x4 userRot =
            float4x4.CreateRotationX(RotXDeg * d2r) *
            float4x4.CreateRotationY(RotYDeg * d2r) *
            float4x4.CreateRotationZ(RotZDeg * d2r);
        float4x4 userTrans = float4x4.CreateTranslation(new float3(OffsetX, OffsetY, OffsetZ));

        if (Anchor == AnchorMode.Part)
        {
            Part? part = FindPart(veh, PartId);
            if (part is null) return false;

            // Pull rotation and position separately — part.MatrixAsmb2Ego bakes
            // in the part's own scale, which would fight our width/height.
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
        double3 centreEcl = veh.GetPositionEcl() + new double3(OffsetX, OffsetY, OffsetZ);
        float3 c = float3.Pack(centreEcl - cam.PositionEcl);

        float4x4.Invert(cam.MVP.view, out float4x4 inv);
        float4x4 basis = float4x4.Identity;
        basis.M11 = inv.M11; basis.M12 = inv.M12; basis.M13 = inv.M13;
        basis.M21 = inv.M21; basis.M22 = inv.M22; basis.M23 = inv.M23;
        basis.M31 = inv.M31; basis.M32 = inv.M32; basis.M33 = inv.M33;

        model = scale * userRot * basis * float4x4.CreateTranslation(c);
        return true;
    }

    private static Part? FindPart(Vehicle veh, string id)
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

    /// Drag-to-change with a typed-value escape hatch (Ctrl+click, built into
    /// DragFloat). Speed is scaled by the master sensitivity.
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

    public static void DrawSettingsWindow()
    {
        if (!SettingsOpen) return;

        ImGui.SetNextWindowSize(new float2(420, 640), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin((ImString)"Minecraft World Screen", ref SettingsOpen, ImGuiWindowFlags.None))
        { ImGui.End(); return; }

        ImGui.Text((ImString)(WorldOn ? (Playing ? "mode: World - playing" : "mode: World - plate")
                                      : "mode: Window"));
        ImGui.Text((ImString)Status);
        ImGui.Text((ImString)_rayDebug);

        bool interact = Interactive;
        if (ImGui.Checkbox((ImString)"Interactive", ref interact)) Interactive = interact;

        if (ImGui.RadioButton((ImString)"Billboard", Anchor == AnchorMode.Billboard))
            Anchor = AnchorMode.Billboard;
        ImGui.SameLine();
        if (ImGui.RadioButton((ImString)"Anchor to part", Anchor == AnchorMode.Part))
            Anchor = AnchorMode.Part;

        if (Anchor == AnchorMode.Part)
        {
            bool hide = HideSubParts;
            if (ImGui.Checkbox((ImString)"Hide subparts", ref hide)) HideSubParts = hide;

            Vehicle? veh = Program.ControlledVehicle;
            if (veh is null) ImGui.Text((ImString)"no controlled vehicle");
            else
            {
                string preview = string.IsNullOrEmpty(PartId) ? "(none)" : PartId;
                if (ImGui.BeginCombo((ImString)"Anchor part", (ImString)preview))
                {
                    foreach (Part p in veh.Parts.Parts)
                    {
                        if (ImGui.Selectable((ImString)p.Id, PartId == p.Id)) PartId = p.Id;
                        if (!HideSubParts)
                            foreach (Part sub in p.SubParts)
                                if (ImGui.Selectable((ImString)$"  {sub.Id}", PartId == sub.Id))
                                    PartId = sub.Id;
                    }
                    ImGui.EndCombo();
                }
            }
        }

        ImGui.Separator();

        // Master drag speed. Fixed speed of its own so it stays usable at any setting.
        float sens = InputSensitivity;
        ImGui.SetNextItemWidth(180f);
        if (ImGui.DragFloat((ImString)"Input sensitivity", ref sens, 0.01f, 0.01f, 10.0f,
                (ImString)"%.2f"))
            InputSensitivity = Math.Clamp(sens, 0.01f, 10.0f);

        ImGui.Text((ImString)"drag to adjust - Ctrl+click to type");

        ImGui.Separator();

        float w = WidthMeters, h = HeightMeters;
        if (NumberInput("Width (m)", ref w, 0.1f, 20f, 0.02f, "%.2f")) WidthMeters = w;
        if (NumberInput("Height (m)", ref h, 0.1f, 20f, 0.02f, "%.2f")) HeightMeters = h;

        float ox = OffsetX, oy = OffsetY, oz = OffsetZ;
        if (NumberInput("Offset X", ref ox, -20f, 20f, 0.02f, "%.2f")) OffsetX = ox;
        if (NumberInput("Offset Y", ref oy, -20f, 20f, 0.02f, "%.2f")) OffsetY = oy;
        if (NumberInput("Offset Z", ref oz, -20f, 20f, 0.02f, "%.2f")) OffsetZ = oz;

        float rx = RotXDeg, ry = RotYDeg, rz = RotZDeg;
        if (NumberInput("Rot X", ref rx, -180f, 180f, 0.25f, "%.1f")) RotXDeg = rx;
        if (NumberInput("Rot Y", ref ry, -180f, 180f, 0.25f, "%.1f")) RotYDeg = ry;
        if (NumberInput("Rot Z", ref rz, -180f, 180f, 0.25f, "%.1f")) RotZDeg = rz;

        float ls = (float)LookSensitivity;
        if (NumberInput("Look sens", ref ls, 0.1f, 3.0f, 0.01f, "%.2f")) LookSensitivity = ls;

        if (ImGui.Button((ImString)"Reset placement"))
        {
            OffsetX = 0f; OffsetY = 3f; OffsetZ = 0f;
            RotXDeg = RotYDeg = RotZDeg = 0f;
            WidthMeters = 2f; HeightMeters = 1.125f;
        }

        ImGui.End();
    }

    // ================= render technique =================

    private sealed class ScreenRenderer : RenderTechnique
    {
        private const int Verts = 6;   // two triangles, no index buffer needed

        private readonly DescriptorSetLayoutEx _setLayout;
        private readonly VkDescriptorSet[] _sets;
        private readonly VkDescriptorImageInfo[] _infos;   // pinned
        private VkWriteDescriptorSet[] _writes;
        private readonly int _frames;
        private readonly BufferEx _posBuf, _uvBuf;
        private VkImageView _view;
        private bool _built;

        public ScreenRenderer(Renderer r, IRenderPassInfo pass, int frames)
            : base("McWorldScreen", r, pass,
                   ModLibrary.Get<ShaderReference>(new[] { "UnlitMeshVert", "UnlitMeshFrag" }))
        {
            _frames = frames;
            var dev = r.Device;

            var poolSize = new VkDescriptorPoolSize
            {
                Type = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = frames,
            };
            DescriptorPool = dev.CreateDescriptorPool(new DescriptorPoolEx.CreateInfo
            {
                MaxSets = frames,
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

            _sets = new VkDescriptorSet[frames];
            dev.AllocateDescriptorSets(DescriptorPool, _setLayout, _sets);

            _infos = GC.AllocateArray<VkDescriptorImageInfo>(frames, pinned: true);
            _writes = new VkWriteDescriptorSet[frames];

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

            // Unit quad in XY, +Z normal. Both the GL readback and the plate
            // are stored bottom-up, so geometric TOP (+Y) samples v = 1.
            Span<float3> pos = stackalloc float3[Verts]
            {
                new float3(-0.5f,  0.5f, 0f),   // TL
                new float3( 0.5f,  0.5f, 0f),   // TR
                new float3( 0.5f, -0.5f, 0f),   // BR
                new float3(-0.5f,  0.5f, 0f),   // TL
                new float3( 0.5f, -0.5f, 0f),   // BR
                new float3(-0.5f, -0.5f, 0f),   // BL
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

        // Two single-attribute bindings, mirroring GizmosRenderer.MakeVertexInput.
        protected override VertexInput? MakeVertexInput() =>
            new VertexInput(2, 2)
                .AddAttributeBinding<float3>(0, 0, VkVertexInputRate.Vertex)
                .AddAttributeBinding<float2>(1, 1, VkVertexInputRate.Vertex);

        public void SetImage(VkImageView view) { _view = view; _built = false; }

        public void Build()
        {
            if (_view.IsNull()) return;

            fixed (VkDescriptorImageInfo* p = _infos)
            {
                for (int f = 0; f < _frames; f++)
                {
                    _infos[f] = new VkDescriptorImageInfo
                    {
                        ImageView = _view,
                        ImageLayout = VkImageLayout.ShaderReadOnlyOptimal,
                        Sampler = Program.PointClampedSampler,
                    };
                    _writes[f] = new VkWriteDescriptorSet
                    {
                        DescriptorType = VkDescriptorType.CombinedImageSampler,
                        DescriptorCount = 1,
                        DstSet = _sets[f],
                        DstBinding = 0,
                        ImageInfo = p + f,
                    };
                }
            }
            Renderer.Device.UpdateDescriptorSets(_writes, default);

            if (_built) Renderer.Device.DestroyPipeline(Pipeline, null);
            CreatePipeline(
                VkPrimitiveTopology.TriangleList,
                VkCullModeFlags.None,                       // double-sided
                VkFrontFace.CounterClockwise,
                VkPolygonMode.Fill,
                RenderingPresets.ReverseZDepthStencil.DepthTestWrite,
                Presets.BlendState.BlendColorAlpha,         // UnlitMesh forces alpha 1
                out Pipeline);
            _built = true;
        }

        public void Render(CommandBuffer cmd, int frameIndex, float4x4 mvp)
        {
            if (!_built) return;
            var set = _sets[frameIndex];
            cmd.BindDescriptorSets<CommandBuffer>(VkPipelineBindPoint.Graphics, PipelineLayout, 0,
                new ReadOnlySpan<VkDescriptorSet>(ref set), default);
            cmd.BindPipeline<CommandBuffer>(VkPipelineBindPoint.Graphics, Pipeline);
            Program.SetViewport(cmd);
            cmd.PushConstants<float4x4>(PipelineLayout, VkShaderStageFlags.VertexBit, ByteSize.Zero, mvp);
            cmd.BindVertexBuffer<BufferEx>(0, _posBuf, ByteSize.Zero);
            cmd.BindVertexBuffer<BufferEx>(1, _uvBuf, ByteSize.Zero);
            cmd.Draw<CommandBuffer>(Verts, 1, 0, 0);
        }

        protected override void OnRebuildFrameResources()
        {
            _built = false;   // base already destroyed the pipeline
            Build();
        }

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