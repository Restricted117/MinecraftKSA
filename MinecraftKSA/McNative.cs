using System.Reflection;
using System.Runtime.InteropServices;

namespace MinecraftKSA;

internal static unsafe class McNative
{
    private const string Dll = "mcclassic";

    private static readonly string[] Dependencies =
    {
        "libwinpthread-1.dll", "libgcc_s_seh-1.dll",
        "zlib1.dll", "libz-1.dll", "glew32.dll", "glfw3.dll",
    };

    static McNative() =>
        NativeLibrary.SetDllImportResolver(typeof(MinecraftKsaMod).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Dll) return IntPtr.Zero;
        var dir = Path.GetDirectoryName(asm.Location) ?? AppContext.BaseDirectory;
        var target = Path.Combine(dir, Dll + ".dll");
        if (!File.Exists(target))
            throw new DllNotFoundException($"[MinecraftKSA] not found: {target}");

        foreach (var dep in Dependencies)
        {
            var p = Path.Combine(dir, dep);
            if (File.Exists(p) && !NativeLibrary.TryLoad(p, out _))
                McLog.Line($"preload FAILED: {dep}");
        }
        if (!NativeLibrary.TryLoad(target, asm, path, out var handle))
            throw new DllNotFoundException(Diagnose(dir, target));
        return handle;
    }

    private static string Diagnose(string dir, string target)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[MinecraftKSA] could not load {target}");
        sb.AppendLine("[MinecraftKSA] present:");
        foreach (var f in Directory.GetFiles(dir, "*.dll"))
            sb.AppendLine($"[MinecraftKSA]   {Path.GetFileName(f)}");
        sb.AppendLine("[MinecraftKSA] expected but absent:");
        foreach (var d in Dependencies)
            if (!File.Exists(Path.Combine(dir, d)))
                sb.AppendLine($"[MinecraftKSA]   {d}");
        sb.AppendLine("[MinecraftKSA] run: objdump -p mcclassic.dll | grep \"DLL Name\"");
        return sb.ToString();
    }

    // ---- GLFW context : MAIN THREAD ONLY -----------------------------------
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_create_context(int w, int h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_destroy_context();

    // ---- paths -------------------------------------------------------------
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mc_set_paths(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? resourceDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dataDir);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mc_resource_dir();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mc_data_dir();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_resources_ok();

    public static string ResourceDir => Marshal.PtrToStringUTF8(mc_resource_dir()) ?? "?";
    public static string DataDir => Marshal.PtrToStringUTF8(mc_data_dir()) ?? "?";

    // ---- game lifecycle : GAME THREAD ONLY ---------------------------------
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_init(int w, int h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_shutdown();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_resize(int w, int h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_frame(void* outPixels, int byteCount);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_width();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_height();

    // ---- input : GAME THREAD ONLY ------------------------------------------
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_key(int key, int action);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_mouse_button(int button, int action);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_scroll(double dy);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_char(uint cp);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_cursor_pos(double x, double y);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_look_delta(double dx, double dy);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_set_focused(int f);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_set_grabbed(int g);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_set_audio_enabled(int on);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_set_audio_muted(int on);


    // ---- status ------------------------------------------------------------
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_should_close();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_is_grabbed();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_last_gl_error();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mc_last_gl_error_where();
    public static string GlErrorWhere => Marshal.PtrToStringAnsi(mc_last_gl_error_where()) ?? "?";

    // ---- settings ----------------------------------------------------------
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_set_fov(int fov);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mc_set_fps_limit(int fps);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mc_get_fps_limit();

    public const int GLFW_RELEASE = 0, GLFW_PRESS = 1, GLFW_REPEAT = 2;
}