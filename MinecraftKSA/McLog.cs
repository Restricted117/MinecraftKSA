using System.Text;

namespace MinecraftKSA;

/// Logging sink. The master on/off switch is MinecraftKsaMod.LoggingEnabled.
/// Every write is flushed to the OS so the last line survives a native crash
/// that takes the console down with it.
internal static class McLog
{
    private static readonly object _gate = new();
    private static StreamWriter? _writer;
    private static bool _triedOpen;

    public static string LogPath { get; private set; } = "";
    public static string LogDir { get; private set; } = "";

    private static bool Enabled => MinecraftKsaMod.LoggingEnabled;

    /// Console + file. Preferred entry point for all mod logging.
    public static void Log(string msg)
    {
        if (!Enabled) return;
        Console.WriteLine($"[MinecraftKSA] {msg}");
        Line(msg);
    }

    /// File only — use when the caller already wrote to the console.
    public static void Line(string msg)
    {
        if (!Enabled) return;
        lock (_gate) { EnsureWriter(); Write(msg); }
    }

    public static void Error(string context, Exception ex)
    {
        if (!Enabled) return;
        Console.WriteLine($"[MinecraftKSA] EXCEPTION {context}: {ex}");
        lock (_gate) { EnsureWriter(); Write($"EXCEPTION {context}: {ex}"); }
    }

    /// Opens the log eagerly. Safe to call when disabled — nothing is created,
    /// and the first Line() after re-enabling opens it lazily.
    public static void Init()
    {
        if (!Enabled) return;
        lock (_gate) EnsureWriter();
    }

    /// Not gated: Unload must always close the handle.
    public static void Shutdown()
    {
        lock (_gate)
        {
            if (_writer is null) return;
            Write("=== log closed ===");
            _writer.Dispose();
            _writer = null;
        }
    }

    public static void OpenFolder()
    {
        try
        {
            var dir = LogDir.Length > 0
                ? LogDir
                : Path.GetDirectoryName(typeof(McLog).Assembly.Location) ?? "";
            if (dir.Length > 0)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }

    // ---- internals -------------------------------------------------------

    private static StreamWriter Open(string path) =>
        new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                         Encoding.UTF8)
        { AutoFlush = true };

    private static void EnsureWriter()
    {
        if (_writer is not null || _triedOpen) return;
        _triedOpen = true;

        var dir = Path.GetDirectoryName(typeof(McLog).Assembly.Location) ?? "";
        var file = Path.Combine(dir, "MinecraftKSA.log");
        try
        {
            _writer = Open(file);
            LogPath = file; LogDir = dir;
        }
        catch
        {
            // mod dir may be read-only (Program Files) — fall back to Documents
            try
            {
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                    "MinecraftKSA");
                Directory.CreateDirectory(dir);
                file = Path.Combine(dir, "MinecraftKSA.log");
                _writer = Open(file);
                LogPath = file; LogDir = dir;
            }
            catch { _writer = null; }
        }

        if (_writer is null) return;
        Write($"=== MinecraftKSA log {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        Write($"log path: {LogPath}");
        Console.WriteLine($"[MinecraftKSA] log file: {LogPath}");
    }

    private static void Write(string msg)
    {
        if (_writer is null) return;
        _writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [t{Environment.CurrentManagedThreadId,2}] {msg}");
        _writer.Flush();
    }
}