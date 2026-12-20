using Newtonsoft.Json.Linq;

namespace SharpFAI.ChartComposition;

public enum BranchTimeMode
{
    ByTime,
    ByFloor,
}

/// <summary>Which branch floor is placed on the main-chart anchor floor.</summary>
public enum BranchStartMode
{
    /// <summary>The branch starting pivot (floor 0) lands on the anchor; the first hit follows it.</summary>
    AnchorRelative,

    /// <summary>
    /// The first branch hit (floor 1) lands on the anchor, so a chart imported as a branch keeps
    /// the alignment it had as a standalone level instead of starting one opening sweep late.
    /// </summary>
    AnchorFirstHit,
}

public enum CompositionSeverity
{
    Information,
    Warning,
    Error,
}

public sealed record BranchMergeSettings(
    BranchTimeMode TimeMode = BranchTimeMode.ByTime,
    bool KeepBpm = true,
    bool HidePlayableTrack = true,
    bool FadeOnPass = false,
    bool CameraFollow = false,
    double Opacity = 100);

public sealed record BranchCompositionSource(
    string Id,
    string Name,
    int AnchorFloor,
    bool AnchorValid,
    JObject Source,
    BranchMergeSettings Merge,
    int HitsoundVolume = 100,
    double PositionX = 0,
    double PositionY = 0,
    double Scale = 100,
    double Opacity = 100,
    double Rotation = 0,
    string? RelativeTo = null,
    BranchStartMode StartMode = BranchStartMode.AnchorRelative);

public sealed record BranchCompositionOptions(
    BranchTimeMode TimeMode = BranchTimeMode.ByTime,
    bool KeepBpm = true,
    bool HidePlayableTrack = true,
    bool FadeOnPass = false,
    bool CameraFollow = false,
    int EarliestStartFloor = 1,
    bool AnimateBranchPlanets = false);

public sealed record CompositionStatistics(
    int MainFloorCountBefore,
    int MainFloorCountAfter,
    int BranchFloorCount,
    int InsertedMidspins,
    int InsertedContinuations,
    int AddedGameplayInputs,
    int SharedCollisionAnchors,
    int RemappedActions,
    int RemappedDecorations,
    int RemappedModEvents,
    int GeneratedDecorations,
    int GeneratedMovementEvents);

public sealed record CompositionDiagnostic(
    CompositionSeverity Severity,
    string Code,
    string Message,
    string? BranchId = null,
    int? MainFloor = null,
    int? SourceFloor = null);

public readonly record struct BranchPlacement(int EntryFloor, double AnchorX, double AnchorY)
{
    public string? PlanetTag { get; init; }
    /// <summary>The first required branch input, or -1 when the branch contains only its starting pivot.</summary>
    public int FirstHitFloor { get; init; } = EntryFloor;
}

public sealed record BranchCompositionResult(
    JObject Chart,
    int[] MainFloorMap,
    IReadOnlyDictionary<double, int> TimeAnchors,
    CompositionStatistics Statistics,
    IReadOnlyList<CompositionDiagnostic> Diagnostics)
{
    public IReadOnlyDictionary<string, BranchPlacement> BranchPlacements { get; init; } =
        new Dictionary<string, BranchPlacement>();
}
