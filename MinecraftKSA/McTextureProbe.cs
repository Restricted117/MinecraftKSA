using System.Reflection;
using Brutal.ImGuiApi;
using KSA;

namespace MinecraftKSA;

internal static class McTextureProbe
{
    // Explicit user action — deliberately NOT gated by LoggingEnabled, so the
    // menu item always produces output.
    private static void W(string m) { Console.WriteLine(m); McLog.Line(m); }

    private static Type[] SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null).ToArray()!; }
    }

    private static void DumpType(Type t)
    {
        W($"[MinecraftKSA] === {t.FullName} ===");
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                   BindingFlags.Instance | BindingFlags.Static |
                                   BindingFlags.DeclaredOnly;
        foreach (var m in t.GetMethods(flags))
        {
            var ps = string.Join(", ", m.GetParameters()
                .Select(p => $"{p.ParameterType.Name} {p.Name}"));
            W($"[MinecraftKSA]   {m.ReturnType.Name} {m.Name}({ps})");
        }
    }

    private static void DumpEnum(Assembly asm, string fullName)
    {
        var t = asm.GetType(fullName);
        if (t is null) { W($"[MinecraftKSA] {fullName}: not found"); return; }
        foreach (var v in Enum.GetValues(t))
            W($"[MinecraftKSA] {t.Name}.{v} = {(int)v}");
    }

    public static void Dump()
    {
        W("[MinecraftKSA] ==== probe ====");
        W($"[MinecraftKSA] resource dir  : {McNative.ResourceDir}");
        W($"[MinecraftKSA] data dir      : {McNative.DataDir}");
        W($"[MinecraftKSA] resources ok  : {McNative.mc_resources_ok()}");
        W($"[MinecraftKSA] last GL stage : {McNative.GlErrorWhere}");
        W($"[MinecraftKSA] texture       : {McTexture.LastInfo}");
        W($"[MinecraftKSA] McDebug.Texture = {McDebug.Texture}");

        var imgui = typeof(ImGui).Assembly;
        DumpEnum(imgui, "Brutal.ImGuiApi.ImTextureStatus");
        DumpEnum(imgui, "Brutal.ImGuiApi.ImTextureFormat");

        foreach (var asm in new[] { imgui, typeof(Program).Assembly })
        {
            W($"[MinecraftKSA] assembly: {asm.GetName().Name}");
            foreach (var t in SafeTypes(asm))
            {
                var n = t.FullName ?? t.Name;
                if (n.Contains("ImGuiBackend") ||
                    n.Contains("ImTextureData") ||
                    n.Contains("TextureSystem") ||
                    n.Contains("BindlessTexture"))
                    DumpType(t);
            }
        }
        W("[MinecraftKSA] ==== end probe ====");
    }

    /// Every texture the ImGui backend knows about. Run before opening the
    /// Minecraft window to see whether anything else uses ImTextureData.
    public static void DumpTextures()
    {
        var pio = ImGui.GetPlatformIO();
        int i = 0;
        foreach (ImTextureDataPtr t in pio.Textures)
        {
            W($"[MinecraftKSA] tex[{i}] id={t.UniqueID} {t.Width}x{t.Height} " +
              $"bpp={t.BytesPerPixel} fmt={t.Format} status={t.Status} " +
              $"texid={t.TexID.Value} backend={t.BackendUserData} " +
              $"refs={t.RefCount} unused={t.UnusedFrames} " +
              $"upd={t.UpdateRect.w}x{t.UpdateRect.h}");
            i++;
        }
        W($"[MinecraftKSA] platform textures: {i}");
    }
}