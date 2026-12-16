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

    private int _pendingW, _pendingH;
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
        _pendingW = _viewW = game.Width;
        _pendingH = _viewH = game.Height;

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

    // --- frame -------------------------------------------------------------

    public void Draw(double dt)
    {
        if (_game.Quit)
        {
            if (Open || WorldMode) Log("game quit -> stopped");
            Open = false;
            McDebug.Texture = false;
            // Stay in the current display mode; in World the green plate returns.
        }

        bool wantAudio = (Open || WorldMode) && McDebug.Texture && _game.Ready && !_game.Quit;
        if (wantAudio != _audioOn)
        {
            _audioOn = wantAudio;
            _game.Enqueue(new McInput(McInput.Audio, wantAudio ? 1 : 0, 0));
            Log(wantAudio ? "audio on" : "audio off");
        }

        // World mode: no ImGui window at all, but keep the texture alive and
        // hand the view to the world panels every frame.
        if (WorldMode)
        {
            Disengage();
            PumpWorld();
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
                Log(want ? "captured (raw look)" : "released");
            }
        }
        _lastGameGrab = gameGrab;

        // --- resolution: sliders on one row --------------------------------
        int pw = _pendingW, ph = _pendingH;
        ImGui.SetNextItemWidth(150f);
        if (ImGui.SliderInt((ImString)"Width", ref pw,
                McGameThread.MinWidth, McGameThread.MaxWidth)) _pendingW = pw;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(150f);
        if (ImGui.SliderInt((ImString)"Height", ref ph,
                McGameThread.MinHeight, McGameThread.MaxHeight)) _pendingH = ph;

        // --- actions on their own row --------------------------------------
        bool dirty = _pendingW != _game.Width || _pendingH != _game.Height;
        if (!dirty) ImGui.BeginDisabled();
        if (ImGui.Button((ImString)"Apply Resolution") && dirty)
            _game.RequestResize(_pendingW, _pendingH);
        if (!dirty) ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button((ImString)"Default Resolution"))
        {
            _pendingW = McGameThread.DefaultWidth;
            _pendingH = McGameThread.DefaultHeight;
            _game.RequestResize(_pendingW, _pendingH);
        }

        ImGui.SameLine();
        ImGui.Text((ImString)$"active {_game.Width}x{_game.Height}");

        // --- fps / look / status -------------------------------------------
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
            if (frame is not null) _tex.Upload(frame.Pixels, frame.W, frame.H);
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

    /// World mode: drain frames and keep the GPU texture alive with no window.
    /// Also feeds the lighting sampler with the pixels we already have.
    private void PumpWorld()
    {
        if (!_game.Ready) { McWorldScreen.ClearTexture(); return; }

        var frame = _game.TakeLatest();
        if (frame is not null) { _viewW = frame.W; _viewH = frame.H; }

        if (!McDebug.Texture)
        {
            if (_tex is not null) { _tex.Dispose(); _tex = null; }
            McWorldScreen.ClearTexture();
            return;
        }

        _tex ??= new McTexture();
        if (frame is not null) _tex.Upload(frame.Pixels, frame.W, frame.H);

        if (_tex.Valid) McWorldScreen.Publish(_tex.View, _tex.Width, _tex.Height, frame?.Pixels);
        else McWorldScreen.ClearTexture();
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

        if (!focused) return;

        foreach (var (imKey, glfwKey) in McKeyMap.Pairs)
        {
            if (ImGui.IsKeyPressed(imKey))
                _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_PRESS));
            if (ImGui.IsKeyReleased(imKey))
                _game.Enqueue(new McInput(McInput.Key, glfwKey, McNative.GLFW_RELEASE));
        }

        ImGui.SetNextFrameWantCaptureKeyboard(true);
        if (_captured || hovered) ImGui.SetNextFrameWantCaptureMouse(true);
    }

    // --- cursor ownership ----------------------------------------------------

    private void ApplyCursor(bool locked)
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
        _engaged = false;
        _captured = false;
        AnyCaptured = false;
        _justEngaged = false;
        _haveLastCursor = false;
        ApplyCursor(false);
    }

    private void StopPlayback()
    {
        Disengage();
        McWorldScreen.ClearTexture();   // before the view it points at goes away
        if (_tex is not null) { _tex.Dispose(); _tex = null; }
    }

    public void DisposeTexture() => StopPlayback();

    public void Dispose()
    {
        if (_audioOn)
        {
            _audioOn = false;
            _game.Enqueue(new McInput(McInput.Audio, 0, 0));
        }

        try
        {
            var win = Program.GetWindow();
            win.OnCursorPos -= OnCursorPos;
            win.OnMouseButton -= OnMouseButton;
            win.OnScroll -= OnScroll;
            win.OnFocus -= OnWindowFocus;
        }
        catch { }

        StopPlayback();
    }
}