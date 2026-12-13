using Brutal.ImGuiApi;

namespace MinecraftKSA;

internal static class McKeyMap
{
    // GLFW key codes from glfw3.h — the C game consumes these directly.
    public static readonly (ImGuiKey Key, int Glfw)[] Pairs =
    {
        (ImGuiKey.W, 87), (ImGuiKey.A, 65), (ImGuiKey.S, 83), (ImGuiKey.D, 68),
        (ImGuiKey.R, 82), (ImGuiKey.B, 66), (ImGuiKey.T, 84), (ImGuiKey.F, 70),
        (ImGuiKey.Space,      32),
        (ImGuiKey.Escape,    256),   // pause menu
        (ImGuiKey.Enter,     257),
        (ImGuiKey.Tab,       258),
        (ImGuiKey.Backspace, 259),
        (ImGuiKey.RightArrow, 262),
        (ImGuiKey.LeftArrow,  263),
        (ImGuiKey.DownArrow,  264),
        (ImGuiKey.UpArrow,    265),
        (ImGuiKey.LeftShift,  340),
        (ImGuiKey.RightShift, 344),
        (ImGuiKey.F5, 294),   // rain toggle

        (ImGuiKey._1, 49), (ImGuiKey._2, 50), (ImGuiKey._3, 51),
        (ImGuiKey._4, 52), (ImGuiKey._5, 53), (ImGuiKey._6, 54),
        (ImGuiKey._7, 55), (ImGuiKey._8, 56), (ImGuiKey._9, 57),
    };
}