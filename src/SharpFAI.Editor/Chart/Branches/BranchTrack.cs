using Newtonsoft.Json.Linq;
using SharpFAI.ChartComposition;
using SharpFAI.Serialization;

namespace SharpFAI.Editor.Chart.Branches;

internal sealed record BranchPresentation(
    double X = 9,
    double Y = -6.8,
    double Opacity = 100,
    double Scale = 100,
    bool FadeOnPass = false,
    bool CameraFollow = false,
    double Rotation = 0,
    string? RelativeTo = null);

internal sealed record BranchTrack(
    string Id,
    string Name,
    int Revision,
    int AnchorFloor,
    bool AnchorValid,
    string Color,
    bool Visible,
    string StartMode,
    BranchPresentation Presentation,
    BranchMergeSettings Merge,
    JObject Source,
    int HitsoundVolume = 100)
{
    /// <summary>Persisted <see cref="StartMode"/> value: the starting pivot lands on the anchor.</summary>
    public const string AnchorRelativeMode = nameof(BranchStartMode.AnchorRelative);

    /// <summary>Persisted <see cref="StartMode"/> value: the first hit lands on the anchor.</summary>
    public const string AnchorFirstHitMode = nameof(BranchStartMode.AnchorFirstHit);

    /// <summary>True when the first branch hit, rather than the starting pivot, aligns to the anchor.</summary>
    public bool FirstHitAligned => StartMode == AnchorFirstHitMode;

    public int FloorCount
    {
        get
        {
            if (Source["angleData"] is JArray angles)
                return angles.Count + 1;
            if (Source["pathData"] is JValue { Type: JTokenType.String })
                return Source.Value<string>("pathData")!.Length + 1;
            return 1;
        }
    }

    public BranchCompositionSource ToCompositionSource() =>
        new(Id, Name, AnchorFloor, AnchorValid, Source, Merge, HitsoundVolume,
            Presentation.X, Presentation.Y, Presentation.Scale, Presentation.Opacity, Presentation.Rotation,
            Presentation.RelativeTo,
            FirstHitAligned ? BranchStartMode.AnchorFirstHit : BranchStartMode.AnchorRelative);

    public JObject ToJson() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["revision"] = Revision,
        ["anchorFloor"] = AnchorFloor,
        ["anchorValid"] = AnchorValid,
        ["color"] = Color,
        ["visible"] = Visible,
        ["startMode"] = StartMode,
        ["presentation"] = new JObject
        {
            ["x"] = Presentation.X,
            ["y"] = Presentation.Y,
            ["opacity"] = Presentation.Opacity,
            ["scale"] = Presentation.Scale,
            ["rotation"] = Presentation.Rotation,
            ["relativeTo"] = Presentation.RelativeTo,
            ["fadeOnPass"] = Presentation.FadeOnPass,
            ["cameraFollow"] = Presentation.CameraFollow,
        },
        ["merge"] = new JObject
        {
            ["timeMode"] = Merge.TimeMode.ToString(),
            ["keepBpm"] = Merge.KeepBpm,
            ["hidePlayableTrack"] = Merge.HidePlayableTrack,
            ["fadeOnPass"] = Merge.FadeOnPass,
            ["cameraFollow"] = Merge.CameraFollow,
            ["opacity"] = Merge.Opacity,
        },
        ["hitsoundVolume"] = Math.Clamp(HitsoundVolume, 0, 100),
        ["source"] = Source.DeepClone(),
    };

    public static BranchTrack Create(string id, string name, int anchorFloor, JObject mainRoot)
    {
        var source = new JObject
        {
            ["settings"] = CopySettings(mainRoot["settings"] as JObject),
            ["angleData"] = new JArray(),
            ["actions"] = new JArray(),
            ["decorations"] = new JArray(),
        };
        return new(id, name, 1, anchorFloor, true, "#63a9ff", true, AnchorRelativeMode,
            new(), new(), source);
    }

    public static BranchTrack? TryParse(JToken? token, out string? error)
    {
        error = null;
        if (token is not JObject json)
        {
            error = "Branch entry is not an object.";
            return null;
        }

        string? id = json.Value<string>("id");
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "Branch entry has no id.";
            return null;
        }

        JObject source = json["source"] is JObject sourceJson ? (JObject)sourceJson.DeepClone() : new JObject();
        if (source["settings"] is not JObject)
            source["settings"] = new JObject();
        if (source["angleData"] is not JArray)
        {
            Level converted = new(source.ToObject<Dictionary<string, object>>()!);
            source["angleData"] = converted.angleData.DeepClone();
            source.Remove("pathData");
        }
        if (source["actions"] is not JArray)
            source["actions"] = new JArray();
        if (source["decorations"] is not JArray)
            source["decorations"] = new JArray();
        source.Remove("sharpFaiBranches");
        source.Remove("sharpFaiAuthoring");

        JObject presentation = json["presentation"] as JObject ?? new JObject();
        JObject merge = json["merge"] as JObject ?? new JObject();
        var timeMode = Enum.TryParse(merge.Value<string>("timeMode"), ignoreCase: true, out BranchTimeMode mode)
            ? mode
            : BranchTimeMode.ByTime;
        return new(
            id,
            json.Value<string>("name") ?? "分轨",
            Math.Max(1, json.Value<int?>("revision") ?? 1),
            json.Value<int?>("anchorFloor") ?? 0,
            json.Value<bool?>("anchorValid") ?? true,
            json.Value<string>("color") ?? "#63a9ff",
            json.Value<bool?>("visible") ?? true,
            json.Value<string>("startMode") == AnchorFirstHitMode ? AnchorFirstHitMode : AnchorRelativeMode,
            new(
                presentation.Value<double?>("x") ?? 9,
                presentation.Value<double?>("y") ?? -6.8,
                presentation.Value<double?>("opacity") ?? 100,
                presentation.Value<double?>("scale") ?? 100,
                presentation.Value<bool?>("fadeOnPass") ?? false,
                presentation.Value<bool?>("cameraFollow") ?? false,
                presentation.Value<double?>("rotation") ?? 0,
                presentation.Value<string>("relativeTo")),
            new(
                timeMode,
                merge.Value<bool?>("keepBpm") ?? true,
                merge.Value<bool?>("hidePlayableTrack") ?? true,
                merge.Value<bool?>("fadeOnPass") ?? false,
                merge.Value<bool?>("cameraFollow") ?? false,
                merge.Value<double?>("opacity") ?? 100),
            source,
            Math.Clamp(json.Value<int?>("hitsoundVolume") ?? 100, 0, 100));
    }

    private static JObject CopySettings(JObject? settings)
    {
        var copy = settings is null ? new JObject() : (JObject)settings.DeepClone();
        foreach (string key in new[]
                 {
                     "bgVideo", "previewImage", "trackTexture",
                     "songOffset", "hitsound", "hitsoundVolume",
                 })
            copy.Remove(key);
        return copy;
    }
}
