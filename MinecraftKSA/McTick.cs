using System.Reflection;
using HarmonyLib;
using KSA;

namespace MinecraftKSA;

/// Marks a method to be called every frame from Program.OnPreRender.
/// Runs with the UI on or off, so it must NOT touch ImGui — no Begin/End,
/// no GetIO. Put ImGui work in a StarMap GUI hook instead.
/// Signatures: void M() or void M(double dt). Instance methods must be on
/// the mod class.
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class TickAttribute : Attribute
{
    /// Minimum seconds between calls. 0 = every frame.
    public double Interval { get; set; } = 0.0;

    /// Lower runs first. Ties keep registration order.
    public int Order { get; set; } = 0;
}

internal static class McTickRunner
{
    private sealed class Entry
    {
        public string Name = "";
        public Action<double> Invoke = _ => { };
        public double Interval;
        public double Accum;
        public int Order;
        public int Seq;
        public bool Faulted;
    }

    private const string HarmonyId = "MinecraftKSA.Tick";
    private static Harmony? _harmony;
    private static readonly List<Entry> _entries = new();

    public static void Install()
    {
        try
        {
            var target = AccessTools.Method(typeof(Program), "OnPreRender");
            var post = AccessTools.Method(typeof(McTickRunner), nameof(OnPreRenderPostfix));
            if (target is null || post is null)
            {
                McLog.Line("Program.OnPreRender not found; tick disabled");
                return;
            }

            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(target, postfix: new HarmonyMethod(post));
            McLog.Line("tick hook installed (Program.OnPreRender)");
        }
        catch (Exception ex) { McLog.Error("tick install", ex); }
    }

    public static void Uninstall()
    {
        try { _harmony?.UnpatchAll(HarmonyId); } catch { }
        _harmony = null;
        _entries.Clear();
    }

    private static void OnPreRenderPostfix(double dtPlayer) => Run(dtPlayer);

    public static void Register(Assembly assembly, object modInstance)
    {
        _entries.Clear();
        int seq = 0;

        foreach (var type in assembly.GetTypes())
        {
            MethodInfo[] methods;
            try
            {
                methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                        | BindingFlags.Static | BindingFlags.Instance
                                        | BindingFlags.DeclaredOnly);
            }
            catch { continue; }   // type-load failures in unrelated types

            foreach (var m in methods)
            {
                var attr = m.GetCustomAttribute<TickAttribute>();
                if (attr is null) continue;

                string name = $"{type.Name}.{m.Name}";

                if (m.ReturnType != typeof(void))
                {
                    McLog.Line($"tick {name}: must return void — skipped");
                    continue;
                }

                var ps = m.GetParameters();
                if (ps.Length > 1 || (ps.Length == 1 && ps[0].ParameterType != typeof(double)))
                {
                    McLog.Line($"tick {name}: expected () or (double dt) — skipped");
                    continue;
                }

                object? target = null;
                if (!m.IsStatic)
                {
                    if (!type.IsInstanceOfType(modInstance))
                    {
                        McLog.Line($"tick {name}: instance methods must be on the mod class — skipped");
                        continue;
                    }
                    target = modInstance;
                }

                // Compile once: no reflection or boxing per frame.
                Action<double> invoke;
                if (ps.Length == 0)
                {
                    Action a = m.IsStatic
                        ? m.CreateDelegate<Action>()
                        : m.CreateDelegate<Action>(target!);
                    invoke = _ => a();
                }
                else
                {
                    invoke = m.IsStatic
                        ? m.CreateDelegate<Action<double>>()
                        : m.CreateDelegate<Action<double>>(target!);
                }

                _entries.Add(new Entry
                {
                    Name = name,
                    Invoke = invoke,
                    Interval = Math.Max(0.0, attr.Interval),
                    Order = attr.Order,
                    Seq = seq++,
                });

                McLog.Line($"tick registered {name}"
                    + (attr.Interval > 0 ? $" (every {attr.Interval:F3}s)" : " (every frame)"));
            }
        }

        // List.Sort is unstable; break ties on registration sequence.
        _entries.Sort((x, y) =>
        {
            int c = x.Order.CompareTo(y.Order);
            return c != 0 ? c : x.Seq.CompareTo(y.Seq);
        });
    }

    private static void Run(double dt)
    {
        if (McDebug.ShuttingDown) return;

        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e.Faulted) continue;

            if (e.Interval > 0.0)
            {
                e.Accum += dt;
                if (e.Accum < e.Interval) continue;
                e.Accum = 0.0;
            }

            try { e.Invoke(dt); }
            catch (Exception ex)
            {
                e.Faulted = true;   // don't spam the log every frame
                McLog.Error($"tick {e.Name} — disabled", ex);
            }
        }
    }
}