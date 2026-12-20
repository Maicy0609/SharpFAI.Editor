using Newtonsoft.Json.Linq;

namespace SharpFAI.Editor.Chart.Branches;

internal static class BranchPlaybackTiming
{
    private const double TimeTolerance = .00002;

    public static double LocalTime(double mainTime, double anchorTime) => mainTime - anchorTime;

    /// <summary>
    /// How far before the anchor the branch timeline starts. Pivot alignment starts at the anchor;
    /// first-hit alignment starts one opening sweep earlier so floor 1 lands on the anchor.
    /// Callers subtract this from the anchor time and keep using the pivot-based formulas below.
    /// </summary>
    public static double AlignOffset(IReadOnlyList<double> branchEntries, bool firstHitAligned) =>
        firstHitAligned && branchEntries.Count > 1 ? branchEntries[1] - branchEntries[0] : 0;

    public static double RendererTime(double branchOrigin, double localTime) =>
        branchOrigin + Math.Max(0, localTime);

    public static (double Start, double End) SelectionWindow(double anchorTime, IReadOnlyList<double> branchEntries, int floor)
    {
        double start = Math.Max(0, anchorTime + branchEntries[floor] - branchEntries[0]);
        double end = anchorTime + branchEntries[^1] - branchEntries[0];
        // The final branch tile must still be a valid start position when it outlasts the main track.
        return (start, Math.Max(start + .001, end));
    }

    public static void ConfigurePreviewSettings(JObject settings)
    {
        settings["offset"] = 0;
        settings["separateCountdownTime"] = false;
        settings["countdownTicks"] = 0;
        settings.Remove("songFilename");
        // The branch's audition slider controls its own gain, even when the main chart has no hitsound.
        settings["hitsound"] = "Kick";
        settings["hitsoundVolume"] = 100;
    }

    public static int FloorAt(IReadOnlyList<double> entryTimes, double rendererTime)
    {
        if (entryTimes.Count == 0)
            return 0;
        int lo = 0, hi = entryTimes.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (entryTimes[mid] <= rendererTime) lo = mid + 1;
            else hi = mid;
        }
        return Math.Clamp(lo - 1, 0, entryTimes.Count - 1);
    }

    public static IEnumerable<int> FindCoincidentHits(
        IReadOnlyList<double> branchEntryTimes,
        IReadOnlyList<double> mainEntryTimes,
        double anchorTime)
    {
        if (branchEntryTimes.Count == 0 || mainEntryTimes.Count == 0)
            yield break;
        for (int i = 1; i < branchEntryTimes.Count; i++)
        {
            double time = anchorTime + branchEntryTimes[i] - branchEntryTimes[0];
            int near = FloorAt(mainEntryTimes, time);
            if (Math.Abs(time - mainEntryTimes[near]) <= TimeTolerance ||
                near + 1 < mainEntryTimes.Count && Math.Abs(time - mainEntryTimes[near + 1]) <= TimeTolerance)
                yield return i;
        }
    }
}
