using KSA;

namespace MinecraftKSA;

/// Bridges KSA parts to world-screen instances. Every placed McMonitor part
/// gets one screen, keyed on Part.InstanceId (Part.Id is the template id and
/// is NOT unique per instance).
internal static class McMonitorPart
{
    public const string TemplateId = "McMonitor";

    /// Screen defaults matching the monitor's 0.64 x 0.36 face.
    private const float DefaultWidth  = 0.60f;
    private const float DefaultHeight = 0.32f;
    private const float FaceOffsetZ   = 0.021f;

    public static bool FollowParts = true;

    public static void Sync(Vehicle? veh)
    {
        var list = McWorldScreen.Instances;

        if (!FollowParts || veh is null)
        {
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].FromPart) RemoveAt(list, i);
            return;
        }

        foreach (var s in list)
            if (s.FromPart) s.Seen = false;

        foreach (Part p in veh.Parts.Parts)
        {
            if (p.Template.Id != TemplateId) continue;

            var s = Find(list, p.InstanceId);
            if (s is null)
            {
                s = new McWorldScreen.Screen
                {
                    Name           = $"Monitor {p.InstanceId}",
                    FromPart       = true,
                    PartInstanceId = p.InstanceId,
                    Anchor         = McWorldScreen.AnchorMode.Part,
                    WidthMeters    = DefaultWidth,
                    HeightMeters   = DefaultHeight,
                    OffsetZ        = FaceOffsetZ,
                };
                list.Add(s);
                McLog.Line($"monitor part {p.InstanceId} -> screen");
            }
            s.Seen = true;
        }

        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].FromPart || list[i].Seen) continue;
            McLog.Line($"monitor part {list[i].PartInstanceId} removed -> screen dropped");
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