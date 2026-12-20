using System.Collections.Concurrent;

namespace MinecraftKSA;

internal readonly record struct McInput(int Kind, int Code, int Action, double A = 0.0, double B = 0.0)
{
    public const int Key = 0, Button = 1, Scroll = 2, Char = 3, Cursor = 4,
                     Look = 5, Focus = 6, Grab = 7, Audio = 8, Fps = 9, Resize = 10;
}

/// One finished frame. Dimensions travel with the buffer so a resize can never
/// hand the UI a new size paired with an old array.
internal sealed class McFrame
{
    public readonly byte[] Pixels;
    public readonly int W, H, Slot;

    public McFrame(int slot, int w, int h)
    {
        Slot = slot; W = w; H = h;
        Pixels = new byte[w * h * 4];
    }
}

/// Owns the GL context for one session. Resolution changes are queued and
/// applied once on the game thread; the ImGui window scales the image.
internal sealed unsafe class McGameThread : IDisposable
{
    // 25% .. 100% of 1920x1080
    public const int MinWidth = 480, MaxWidth = 1920;
    public const int MinHeight = 270, MaxHeight = 1080;

    // Classic's default window size
    public const int DefaultWidth = 854, DefaultHeight = 480;

    public const int MinFps = 30, MaxFps = 120;
    private const int UncappedCeiling = 240;

    private readonly Thread _thread;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<McInput> _input = new();

    private McFrame[] _slots;
    private McFrame? _latest;
    private int _uiSlot = -1;

    private int _w, _h;
    private int _pendingW = -1, _pendingH = -1;

    private volatile bool _ready;
    private volatile bool _quit;
    private int _grabbed = 1;
    private int _fps = 60;
    private int _failed, _glError, _frameFailWarned;

    public int Width => Volatile.Read(ref _w);
    public int Height => Volatile.Read(ref _h);
    public bool Ready => _ready;
    public bool Quit => _quit;
    public bool GameGrabbed => Volatile.Read(ref _grabbed) != 0;
    public bool Failed => Volatile.Read(ref _failed) != 0;
    public int LastGlError => Interlocked.Exchange(ref _glError, 0);

    /// Reads the native limit (0 = Unlimited). Writing queues a change onto the
    /// game thread, so the in-game buttons and the host slider stay in sync.
    public int TargetFps
    {
        get => Volatile.Read(ref _fps);
        set => Enqueue(new McInput(McInput.Fps, Math.Clamp(value, MinFps, MaxFps), 0));
    }

    public McGameThread(string resourceDir, string dataDir, int w, int h)
    {
        _w = Math.Clamp(w, MinWidth, MaxWidth);
        _h = Math.Clamp(h, MinHeight, MaxHeight);
        _slots = NewSlots(_w, _h);

        Log($"McGameThread ctor {_w}x{_h}, {_w * _h * 4} bytes/slot");
        Log($"  resources -> {resourceDir}");
        Log($"  saves     -> {dataDir}");

        _thread = new Thread(() => Run(resourceDir, dataDir))
        {
            IsBackground = true,
            Name = "MinecraftKSA GL",
        };
        _thread.Start();
    }

    private static McFrame[] NewSlots(int w, int h) =>
        new[] { new McFrame(0, w, h), new McFrame(1, w, h), new McFrame(2, w, h) };

    private static void Log(string m)
    {
        Console.WriteLine($"[MinecraftKSA] {m}");
        McLog.Line(m);
    }

    public void Enqueue(in McInput e) => _input.Enqueue(e);

    /// Queued, applied once on the game thread. Never call this per frame.
    public void RequestResize(int w, int h)
    {
        Enqueue(new McInput(McInput.Resize,
            Math.Clamp(w, MinWidth, MaxWidth),
            Math.Clamp(h, MinHeight, MaxHeight)));
    }

    /// The returned frame is guaranteed not to be written by the GL thread,
    /// and its dimensions always match its buffer.
    public McFrame? TakeLatest()
    {
        var f = Interlocked.Exchange(ref _latest, null);
        if (f is not null) Volatile.Write(ref _uiSlot, f.Slot);
        return f;
    }

    private int EffectiveFps()
    {
        int f = Volatile.Read(ref _fps);
        return f <= 0 ? UncappedCeiling : Math.Clamp(f, 10, UncappedCeiling);
    }

    private void ApplyResize()
    {
        int nw = Interlocked.Exchange(ref _pendingW, -1);
        int nh = Interlocked.Exchange(ref _pendingH, -1);
        if (nw < 0 || nh < 0) return;
        if (nw == _w && nh == _h) return;

        // Drop the published frame: it is the old size.
        Interlocked.Exchange(ref _latest, null);

        McNative.mc_resize(nw, nh);
        int aw = McNative.mc_width(), ah = McNative.mc_height();
        if (aw < 1 || ah < 1) { Log($"mc_resize({nw},{nh}) failed"); return; }

        // Replace the slots wholesale. Any frame the UI still holds keeps its
        // old buffer and old dimensions, so it stays consistent and alive.
        Volatile.Write(ref _slots, NewSlots(aw, ah));
        Volatile.Write(ref _w, aw);
        Volatile.Write(ref _h, ah);
        Volatile.Write(ref _uiSlot, -1);
        Log($"resized -> {aw}x{ah}");
    }

    private void Run(string resourceDir, string dataDir)
    {
        Log("GL thread started");
        try
        {
            McNative.mc_set_paths(resourceDir, dataDir);
            Log($"resource dir : {McNative.ResourceDir}");
            Log($"data dir     : {McNative.DataDir}");
            Log($"resources ok : {McNative.mc_resources_ok()}");

            Log($"mc_init({_w},{_h}) ...");
            if (McNative.mc_init(_w, _h) == 0)
            {
                Log("mc_init FAILED");
                Interlocked.Exchange(ref _failed, 1);
                return;
            }

            Volatile.Write(ref _w, McNative.mc_width());
            Volatile.Write(ref _h, McNative.mc_height());
            Volatile.Write(ref _slots, NewSlots(_w, _h));
            Log($"mc_init ok — native target {_w}x{_h}");
            _ready = true;

            int write = 0;
            long frames = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            while (!_cts.IsCancellationRequested)
            {
                int fps = EffectiveFps();
                long target = sw.ElapsedMilliseconds + Math.Max(1, 1000 / fps);

                while (_input.TryDequeue(out var e))
                {
                    if (e.Kind == McInput.Resize)
                    {
                        Volatile.Write(ref _pendingW, e.Code);
                        Volatile.Write(ref _pendingH, e.Action);
                    }
                    else Apply(e);
                }
                ApplyResize();

                var slots = Volatile.Read(ref _slots);
                int pubSlot = Volatile.Read(ref _latest)?.Slot ?? -1;
                int ui = Volatile.Read(ref _uiSlot);
                for (int n = 0; n < 3; n++)
                {
                    write = (write + 1) % 3;
                    if (write != pubSlot && write != ui) break;
                }
                var slot = slots[write];

                int ok;
                fixed (byte* p = slot.Pixels)
                    ok = McNative.mc_frame(p, slot.Pixels.Length);

                if (ok == 0)
                {
                    if (Interlocked.Exchange(ref _frameFailWarned, 1) == 0)
                        Log($"mc_frame returned 0 @ {McNative.GlErrorWhere}");
                    Thread.Sleep(8);
                }

                int err = McNative.mc_last_gl_error();
                if (err != 0) Interlocked.Exchange(ref _glError, err);

                // Only publish if the slots weren't swapped out from under us.
                if (ReferenceEquals(slots, Volatile.Read(ref _slots)))
                    Interlocked.Exchange(ref _latest, slot);

                Interlocked.Exchange(ref _grabbed, McNative.mc_is_grabbed());

                int nf = McNative.mc_get_fps_limit();
                int prevF = Interlocked.Exchange(ref _fps, nf);
                if (prevF != nf) Log($"fps limit -> {nf}");

                frames++;
                if (frames == 1) Log("first frame rendered + read back");
                if (frames % 300 == 0) Log($"heartbeat: {frames} frames @ {fps} fps");

                if (McNative.mc_should_close() != 0)
                {
                    Log("mc_should_close — quit via in-game menu");
                    _quit = true;
                    break;
                }

                int sleep = (int)(target - sw.ElapsedMilliseconds);
                if (sleep > 0) Thread.Sleep(sleep);
            }
            Log($"GL loop exited after {frames} frames");
        }
        catch (Exception ex)
        {
            Log($"GL thread EXCEPTION: {ex}");
            Interlocked.Exchange(ref _failed, 1);
        }
        finally
        {
            Interlocked.Exchange(ref _grabbed, 0);
            if (_ready)
            {
                Log("mc_shutdown ...");
                McNative.mc_shutdown();
                Log("mc_shutdown done");
            }
            _ready = false;
            Log("GL thread ended");
        }
    }

    private static void Apply(in McInput e)
    {
        switch (e.Kind)
        {
            case McInput.Key: McNative.mc_key(e.Code, e.Action); break;
            case McInput.Button: McNative.mc_mouse_button(e.Code, e.Action); break;
            case McInput.Scroll: McNative.mc_scroll(e.A); break;
            case McInput.Char: McNative.mc_char((uint)e.Code); break;
            case McInput.Cursor: McNative.mc_cursor_pos(e.A, e.B); break;
            case McInput.Look: McNative.mc_look_delta(e.A, e.B); break;
            case McInput.Focus: McNative.mc_set_focused(e.Code); break;
            case McInput.Grab: McNative.mc_set_grabbed(e.Code); break;
            // Mute, not stop. Code is 1 for audible, 0 for silent; the streams
            // keep advancing so unmuting resumes mid-track.
            case McInput.Audio: McNative.mc_set_audio_muted(e.Code == 0 ? 1 : 0); break;
            case McInput.Fps: McNative.mc_set_fps_limit(e.Code); break;
        }
    }

    public void Dispose()
    {
        Log("McGameThread.Dispose — cancelling");
        _cts.Cancel();
        if (!_thread.Join(5000)) Log("WARNING: GL thread did not exit within 5s");
        Interlocked.Exchange(ref _grabbed, 0);
        _cts.Dispose();
        Log("McGameThread.Dispose done");
    }
}