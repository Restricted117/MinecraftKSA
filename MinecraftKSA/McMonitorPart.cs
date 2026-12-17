using KSA;

namespace MinecraftKSA;

/// Bridges KSA parts to world-screen instances across EVERY vessel, not just
/// the controlled one. Screens are keyed on Part.InstanceId — Part.Id is the
/// template id and repeats across instances, so it cannot be used as a key.
internal static class McMonitorPart
{
    public const string TemplateId = "McMonitor";

    /// Screen defaults matching the monitor's 0.64 x 0.36 face.
    private const float DefaultWidth = 0.60f;
    private const float DefaultHeight = 0.32f;
    private const float FaceOffsetZ = 0.021f;

    public static bool FollowParts = true;

    /// Parts only change in the editor, so a light throttle is plenty.
    public static int SyncEveryFrames = 6;
    private static int _tick;

    public static void SyncAll()
    {
        var list = McWorldScreen.Instances;

        // Free screens created before a vessel was controlled adopt one now.
        Vehicle? controlled = Program.ControlledVehicle;
        foreach (var s in list)
            if (!s.FromPart && s.HostVehicle is null && controlled is not null and not KittenEva)
                s.HostVehicle = controlled;

        if (!FollowParts)
        {
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].FromPart) RemoveAt(list, i);
            DropDead(list);
            return;
        }

        if ((_tick++ % System.Math.Max(1, SyncEveryFrames)) != 0) { DropDead(list); return; }

        // CurrentSystem is null before a system is instantiated. Guard BEFORE
        // clearing Seen, or every part screen would be marked unseen and then
        // dropped by the sweep below.
        if (Universe.CurrentSystem is not { } system) { DropDead(list); return; }

        foreach (var s in list)
            if (s.FromPart) s.Seen = false;

        foreach (Astronomical a in system.All.AsSpan())
        {
            if (a is not Vehicle v) continue;
            if (v.IsDisposed) continue;
            if (v is KittenEva) continue;          // no monitors on an EVA suit
            SyncOne(v);
        }

        for (int i = list.Count - 1; i >= 0; i--)
        {
            var s = list[i];
            if (s.FromPart && !s.Seen) RemoveAt(list, i);
        }
        DropDead(list);
    }

    private static void SyncOne(Vehicle veh)
    {
        var list = McWorldScreen.Instances;
        foreach (Part p in veh.Parts.Parts)
        {
            if (p.Template.Id != TemplateId) continue;

            var s = Find(list, p.InstanceId);
            if (s is null)
            {
                s = new McWorldScreen.Screen
                {
                    Name = $"Monitor {p.InstanceId}",
                    FromPart = true,
                    HostVehicle = veh,
                    PartInstanceId = p.InstanceId,
                    Anchor = McWorldScreen.AnchorMode.Part,
                    WidthMeters = DefaultWidth,
                    HeightMeters = DefaultHeight,
                    OffsetZ = FaceOffsetZ,
                };
                list.Add(s);
                McLog.Line($"monitor part {p.InstanceId} on '{veh.Id}' -> screen");
            }
            s.HostVehicle = veh;
            s.Seen = true;
        }
    }

    private static void DropDead(List<McWorldScreen.Screen> list)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var s = list[i];
            if (s.HostVehicle is null || s.HostVehicle.IsDisposed || s.HostVehicle is KittenEva)
                RemoveAt(list, i);
        }
    }

    private static McWorldScreen.Screen? Find(List<McWorldScreen.Screen> list, uint instanceId)
    {
        foreach (var s in list)
            if (s.FromPart && s.PartInstanceId == instanceId) return s;
        return null;
    }

    private static void RemoveAt(List<McWorldScreen.Screen> list, int i)
    {
        McWorldScreen.OnScreenRemoved(list[i]);
        list.RemoveAt(i);
        if (McWorldScreen.SelectedIndex >= list.Count)
            McWorldScreen.SelectedIndex = list.Count - 1;
        if (McWorldScreen.SelectedIndex < 0) McWorldScreen.SelectedIndex = 0;
    }
}