using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using KSA;

namespace MinecraftKSA;

internal sealed class McWindow : IDisposable
{
    private readonly McGameThread _game;
    private IMcTexture? _tex;

    private bool _engaged;          // user clicked into the view; sticky across pause
    private bool _captured;         // engaged && game grabbed && focused
    private bool _cursorOwned;      // we changed the GLFW cursor mode
    private bool _lastGameGrab = true;
    private bool _audioOn;
    private bool _justEngaged;
    private int _frame;

    /// True while we are actually forwarding input to the game.
    private bool _forwarding;

    /// Physical Escape state, so it can be forwarded on edges only. ImGui's
    /// IsKeyPressed defaults to repeat = true, and Escape toggles the pause
    /// menu — repeating it flaps the menu while the key is held.
    private bool _escDown;

    private int _viewW, _viewH;

    // raw-count look
    private double2 _lastCursor;
    private bool _haveLastCursor;
    private double _lookSensitivity = 1.0;

    /// True while this window owns the mouse; the world panels defer to it.
    internal static bool AnyCaptured;

    public bool Open;
    public bool Captured => _captured;

    public McWindow(McGameThread game)
    {
        _game = game;
        _viewW = game.Width;
        _viewH = game.Height;

        try
        {
            var win = Program.GetWindow();
            win.OnCursorPos += OnCursorPos;
            win.OnMouseButton += OnMouseButton;
            win.OnScroll += OnScroll;
            win.OnFocus += OnWindowFocus;
        }
        catch (Exception ex) { McLog.Error("subscribe input", ex); }
    }

    private static void Log(string m)
    {
        Console.WriteLine($"[MinecraftKSA] {m}");
        McLog.Line(m);
    }

    private bool WorldMode => McDebug.Display == McDisplayMode.World;

    private bool CanCapture =>
        Open && !WorldMode && McDebug.Texture && _game.Ready && !_game.Quit
        && _tex is { Valid: true };

    // ================= input state reconciliation =================

    /// Minecraft keeps its own key-down and button-down state. We stop
    /// forwarding on disengage, so anything held at that moment would never
    /// get its release and would stay down until physically pressed again.
    /// Releases for keys that aren't down are harmless no-ops.
    private void ClearAllInput()
    {
        if (McDebug.ShuttingDown || _game.Quit) return;

        foreach (var (_, glfwKey) in McKeyMap.Pairs)
            _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
        for (int b = 0; b < 3; b++)
            _game.Enqueue(new McInput(McInput.Button, b, McNative.GLFW_RELEASE));
    }

    /// Clear, then re-send every key that is physically down right now.
    /// Clearing alone on capture would break a held key: we'd send its release
    /// and ImGui.IsKeyPressed would never re-fire, so it would stay up until
    /// re-pressed.
    ///
    /// Escape is deliberately excluded. It's a toggle in Minecraft, and the
    /// keypress that closed the pause menu is usually still held when the
    /// grab-edge re-engage fires — replaying it immediately re-opened the menu.
    /// Mouse buttons are excluded too: the engaging click is intentionally
    /// swallowed here so it doesn't punch.
    private void ResyncInput()
    {
        ClearAllInput();
        if (McDebug.ShuttingDown || _game.Quit) return;

        foreach (var (imKey, glfwKey) in McKeyMap.Pairs)
        {
            if (imKey == ImGuiKey.Escape) continue;
            if (ImGui.IsKeyDown(imKey))
                _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
        }
    }

    /// Idempotent: only fires on the forwarding -> not-forwarding transition.
    private void StopForwarding()
    {
        if (!_forwarding) return;
        _forwarding = false;
        ClearAllInput();
    }

    // --- raw input (only while this window owns capture) --------------------

    private void OnCursorPos(GlfwWindow window, double2 pos)
    {
        if (!_captured) { _haveLastCursor = false; return; }

        if (_haveLastCursor)
        {
            double dx = pos.X - _lastCursor.X;
            double dy = pos.Y - _lastCursor.Y;
            if (dx != 0.0 || dy != 0.0)
                _game.Enqueue(new McInput(McInput.Look, 0, 0,
                    dx * _lookSensitivity, dy * _lookSensitivity));
        }
        _lastCursor = pos;
        _haveLastCursor = true;
    }

    private void OnMouseButton(GlfwWindow window, GlfwMouseButton button,
                               GlfwButtonAction action, GlfwModifier mods)
    {
        if (!_captured) return;

        int b = button switch
        {
            GlfwMouseButton.Number1 => 0,
            GlfwMouseButton.Number2 => 1,
            GlfwMouseButton.Number3 => 2,
            _ => -1,
        };
        if (b < 0) return;

        int act = action == GlfwButtonAction.Press
            ? McNative.GLFW_PRESS
            : McNative.GLFW_RELEASE;
        _game.Enqueue(new McInput(McInput.Button, b, act));
    }

    private void OnScroll(GlfwWindow window, double2 offset)
    {
        if (!_captured || offset.Y == 0.0) return;
        _game.Enqueue(new McInput(McInput.Scroll, 0, 0, offset.Y));
    }

    private void OnWindowFocus(GlfwWindow window, GlfwFocusEvent focusEvent)
    {
        if (focusEvent == GlfwFocusEvent.LostFocus) Disengage();
    }

    // --- tick: no ImGui -----------------------------------------------------

    /// Driven from [Tick] on Program.OnPreRender, so it runs with the UI on or
    /// off. Quit handling, the audio decision and the world-mode frame pump
    /// need no ImGui, so they live here rather than in Draw — otherwise hiding
    /// KSA's UI would freeze the monitors and leave audio stuck on.
    public void Tick(double dt)
    {
        if (McDebug.ShuttingDown) return;

        if (_game.Quit)
        {
            if (Open || WorldMode) Log("game quit -> stopped");
            Open = false;
            McDebug.Texture = false;
            // Stay in the current display mode; in World the plate returns.
        }

        // Audio only while actually playing through a surface: a surface must
        // own the mouse AND Minecraft must be grabbed (not sitting in a menu).
        bool surfaceCaptured = _captured || McWorldScreen.Captured;
        bool wantAudio = McDebug.Texture && _game.Ready && !_game.Quit
                      && surfaceCaptured && _game.GameGrabbed;

        if (wantAudio != _audioOn)
        {
            _audioOn = wantAudio;
            _game.Enqueue(new McInput(McInput.Audio, wantAudio ? 1 : 0, 0));
            Log(wantAudio ? "audio on" : "audio off");
        }

        // World mode has no ImGui window at all, but the texture must stay
        // alive for the world panels and the monitor parts.
        if (WorldMode) PumpWorld();
    }

    /// World mode: drain frames and keep the GPU texture alive with no window.
    /// Feeds the lighting sampler, the world quad, and the monitor parts.
    private void PumpWorld()
    {
        if (!_game.Ready) { McWorldScreen.ClearTexture(); return; }

        var frame = _game.TakeLatest();
        if (frame is not null) { _viewW = frame.W; _viewH = frame.H; }

        if (!McDebug.Texture)
        {
            McMonitorPart.RestoreTexture();   // before the view it points at goes away
            if (_tex is not null) { _tex.Dispose(); _tex = null; }
            McWorldScreen.ClearTexture();
            return;
        }

        _tex ??= new McTexture();
        if (frame is not null) _tex.Upload(frame.Pixels, frame.W, frame.H);

        if (_tex.Valid)
            McWorldScreen.Publish(_tex.View, _tex.Width, _tex.Height, frame?.Pixels);
        else McWorldScreen.ClearTexture();

        if (frame is not null)
            McMonitorPart.PublishFrame(frame.Pixels, frame.W, frame.H);
    }

    // --- GUI frame ----------------------------------------------------------

    public void Draw(double dt)
    {
        if (McDebug.ShuttingDown) return;

        // World mode: the pump and the audio decision are in Tick. All that's
        // left here is releasing the cursor, which touches ImGui.
        if (WorldMode)
        {
            Disengage();
            return;
        }

        McWorldScreen.ClearTexture();

        if (!Open)
        {
            McDebug.Texture = false;
            StopPlayback();
            return;
        }

        var flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        if (_captured) flags |= ImGuiWindowFlags.NoMove;

        ImGui.SetNextWindowViewport(ImGui.GetMainViewport().ID);
        ImGui.SetNextWindowSize(new float2(900, 640), ImGuiCond.FirstUseEver);
        if (_captured) ImGui.SetNextWindowFocus();

        if (!ImGui.Begin((ImString)"MinecraftKSA", ref Open, flags))
        {
            ImGui.End();
            McDebug.Texture = false;
            StopPlayback();
            return;
        }

        if (!_game.Ready)
        {
            Disengage();
            ImGui.Text((ImString)"initialising game thread...");
            ImGui.Text((ImString)$"resources: {McNative.ResourceDir}");
            ImGui.End();
            return;
        }

        _frame++;
        if (!McDebug.Texture && _tex is not null) StopPlayback();

        bool canCapture = CanCapture;
        if (!canCapture) Disengage();

        bool focused = ImGui.IsWindowFocused();
        if (!focused) Disengage();

        bool gameGrab = _game.GameGrabbed;
        if (canCapture)
        {
            // Don't steal the mouse back from a world panel.
            if (gameGrab && !_lastGameGrab && focused && !McWorldScreen.Captured)
                _engaged = true;

            if (_engaged && focused && ImGui.IsKeyPressed(ImGuiKey.Escape)) _engaged = false;

            bool want = _engaged && focused && gameGrab && !McWorldScreen.Captured;
            if (want != _captured)
            {
                _captured = want;
                AnyCaptured = want;
                ApplyCursor(want);

                if (want)
                {
                    // Clean slate, then restore whatever is physically held.
                    ResyncInput();
                    _forwarding = true;
                }
                else
                {
                    StopForwarding();
                }

                Log(want ? "captured (raw look)" : "released");
            }
        }
        _lastGameGrab = gameGrab;

        // --- fps / look / status -------------------------------------------
        // Resolution lives in the Screen Spawner window, not here.
        int fps = _game.TargetFps;
        ImGui.SetNextItemWidth(150f);
        if (ImGui.SliderInt((ImString)"FPS Limit", ref fps,
                McGameThread.MinFps, McGameThread.MaxFps, (ImString)"%d"))
            _game.TargetFps = fps;

        ImGui.SameLine();
        float sens = (float)_lookSensitivity;
        ImGui.SetNextItemWidth(150f);
        if (ImGui.SliderFloat((ImString)"Look sens", ref sens, 0.1f, 3.0f, (ImString)"%.2f"))
            _lookSensitivity = sens;

        ImGui.SameLine();
        ImGui.Text((ImString)(!McDebug.Texture ? "stopped"
                            : !canCapture ? "starting..."
                            : _captured ? "captured - Esc to release"
                            : !gameGrab ? "paused"
                            : "click view to capture"));

        // --- fixed-resolution letterboxed view -----------------------------
        var frame = _game.TakeLatest();
        if (frame is not null) { _viewW = frame.W; _viewH = frame.H; }

        int gw = Math.Max(1, _viewW);
        int gh = Math.Max(1, _viewH);
        var avail = ImGui.GetContentRegionAvail();
        float reserve = ImGui.GetTextLineHeightWithSpacing();   // GL error line only
        float scale = MathF.Min(avail.X / gw, MathF.Max(1f, avail.Y - reserve) / gh);
        if (scale <= 0f || float.IsNaN(scale) || float.IsInfinity(scale)) scale = 1f;
        var drawSize = new float2(gw * scale, gh * scale);

        var rectMin = ImGui.GetCursorScreenPos();

        if (McDebug.Texture)
        {
            _tex ??= new McTexture();
            if (frame is not null)
            {
                // Bottom-up for ImGui and the world quad; the part gets its own
                // top-down copy so its glTF UVs match the placeholder's.
                _tex.Upload(frame.Pixels, frame.W, frame.H);
                McMonitorPart.PublishFrame(frame.Pixels, frame.W, frame.H);
            }
        }

        _justEngaged = false;

        if (canCapture && _tex is not null && _tex.Valid)
        {
            // GL origin is bottom-left -> flip V.
            ImGui.Image(_tex.Ref, drawSize, new float2(0, 1), new float2(1, 0));
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            RouteGuiAndKeys(gw, gh, min, max, focused, gameGrab);
        }
        else
        {
            if (!McDebug.Texture)
            {
                var btn = new float2(180f, 52f);
                ImGui.SetCursorScreenPos(new float2(
                    rectMin.X + (drawSize.X - btn.X) * 0.5f,
                    rectMin.Y + (drawSize.Y - btn.Y) * 0.5f));
                if (ImGui.Button((ImString)"Play", btn))
                {
                    McDebug.Texture = true;
                    Log("Play -> texture upload on");
                }
            }
            else
            {
                var label = (ImString)"creating texture...";
                var ts = ImGui.CalcTextSize(label);
                ImGui.SetCursorScreenPos(new float2(
                    rectMin.X + (drawSize.X - ts.X) * 0.5f,
                    rectMin.Y + (drawSize.Y - ts.Y) * 0.5f));
                ImGui.Text(label);
            }

            // Reserve the view rect AFTER the widget so the layout cursor ends
            // at rectMax and anything below lands under the view.
            ImGui.SetCursorScreenPos(rectMin);
            ImGui.Dummy(drawSize);
        }

        int err = _game.LastGlError;
        if (err != 0) ImGui.Text((ImString)$"GL {err} @ {McNative.GlErrorWhere}");

        ImGui.End();

        if (!Open)
        {
            McDebug.Texture = false;
            StopPlayback();
        }
    }

    /// Menu-mode cursor/clicks and keyboard. While captured, look/buttons/wheel
    /// come from the GLFW handlers above as raw device counts.
    private void RouteGuiAndKeys(int gw, int gh, float2 min, float2 max,
                                 bool focused, bool gameGrab)
    {
        var io = ImGui.GetIO();
        float rw = MathF.Max(1f, max.X - min.X);
        float rh = MathF.Max(1f, max.Y - min.Y);
        bool hovered = ImGui.IsMouseHoveringRect(min, max);

        if (!_captured)
        {
            // Absolute cursor for the in-game GUI. Positional, so it must be
            // mapped through the displayed rect.
            _game.Enqueue(new McInput(McInput.Cursor, 0, 0,
                (io.MousePos.X - min.X) * gw / rw,
                (io.MousePos.Y - min.Y) * gh / rh));

            if (hovered)
            {
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && gameGrab && !_engaged
                    && !McWorldScreen.Captured)
                {
                    _engaged = true;
                    _justEngaged = true;
                    Log("click view -> engage");
                }

                // Don't let the engaging click also punch.
                if (!_justEngaged)
                {
                    for (int b = 0; b < 3; b++)
                    {
                        var mb = (ImGuiMouseButton)b;
                        if (ImGui.IsMouseClicked(mb))
                            _game.Enqueue(new McInput(McInput.Button, b, McNative.GLFW_PRESS));
                        if (ImGui.IsMouseReleased(mb))
                            _game.Enqueue(new McInput(McInput.Button, b, McNative.GLFW_RELEASE));
                    }

                    if (Math.Abs(io.MouseWheel) > 0.01)
                        _game.Enqueue(new McInput(McInput.Scroll, 0, 0, io.MouseWheel));
                }
            }
        }

        if (!focused) { StopForwarding(); return; }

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
                    _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
                if (!esc && _escDown)
                    _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
                continue;
            }

            if (ImGui.IsKeyPressed(imKey))
                _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
            if (ImGui.IsKeyReleased(imKey))
                _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
        }

        _escDown = esc;
        _forwarding = true;

        ImGui.SetNextFrameWantCaptureKeyboard(true);
        if (_captured || hovered) ImGui.SetNextFrameWantCaptureMouse(true);
    }

    // --- cursor ownership ----------------------------------------------------

    private void ApplyCursor(bool locked)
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

                // Same convention KSA uses for its fly camera: ImGui ignores the
                // mouse so Cursor.SetDesktopPosition can't fight the virtual cursor.
                io.ConfigFlags |= ImGuiConfigFlags.NoMouse;
                _haveLastCursor = false;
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

                _haveLastCursor = false;
            }
        }
        catch (Exception ex) { McLog.Error("ApplyCursor", ex); }
    }

    private void Disengage()
    {
        StopForwarding();
        _engaged = false;
        _captured = false;
        AnyCaptured = false;
        _justEngaged = false;
        _haveLastCursor = false;
        _escDown = false;
        ApplyCursor(false);
    }

    private void StopPlayback()
    {
        Disengage();
        McMonitorPart.RestoreTexture();   // before any view it points at goes away
        McWorldScreen.ClearTexture();
        if (_tex is not null)
        {
            if (!McDebug.ShuttingDown) _tex.Dispose();
            _tex = null;
        }
    }

    public void DisposeTexture() => StopPlayback();

    public void Dispose()
    {
        if (_audioOn)
        {
            _audioOn = false;
            _game.Enqueue(new McInput(McInput.Audio, 0, 0));
        }

        // The window may already be destroyed; unsubscribing would call GLFW.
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

        StopPlayback();
    }
}