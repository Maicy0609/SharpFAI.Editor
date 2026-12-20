using Newtonsoft.Json.Linq;
using SharpFAI.Framework;
using SharpFAI.Serialization;
using SharpFAI.Util;

namespace SharpFAI.ChartComposition;

public sealed class CompositionException(IReadOnlyList<CompositionDiagnostic> diagnostics)
    : InvalidOperationException(diagnostics.FirstOrDefault(item => item.Severity == CompositionSeverity.Error)?.Message
        ?? "The branch composition could not be completed.")
{
    public IReadOnlyList<CompositionDiagnostic> Diagnostics { get; } = diagnostics;
}

public static partial class ChartComposer
{
    private const double Midspin = 999;
    private const double CollisionDelay = .001;
    private const double TimeTolerance = 0.00002;
    private const double GamePi = (double)MathF.PI;

    public static BranchCompositionResult Compose(
        JObject main,
        IReadOnlyList<BranchCompositionSource> branches,
        BranchCompositionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(branches);
        options ??= new();
        ValidateOptions(options);

        JObject mainRoot = (JObject)main.DeepClone();
        mainRoot.Remove("sharpFaiBranches");
        mainRoot.Remove("sharpFaiAuthoring");
        Level mainLevel = ToLevel(mainRoot);
        _ = FloorCount(mainLevel);
        BranchInput[] inputs = ReadBranches(branches);

        return options.TimeMode switch
        {
            BranchTimeMode.ByTime => ComposeByTime(mainLevel, inputs, options),
            BranchTimeMode.ByFloor => ComposeByFloor(mainLevel, inputs, options),
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.TimeMode, "Unknown branch time mode."),
        };
    }

    private static BranchCompositionResult ComposeByTime(
        Level main,
        IReadOnlyList<BranchInput> branches,
        BranchCompositionOptions options)
    {
        if (branches.Count == 0)
            return EmptyResult(main);

        Timeline mainTime = ReadTimeline(main, "main chart");
        if (options.EarliestStartFloor >= mainTime.Times.Length)
            throw Error("branch.anchor.invalid", "The earliest branch floor is outside the main chart.");
        var prepared = new List<(BranchCompositionSource Branch, Level Level, Timeline Original, double[] Times)>();
        var collisionDiagnostics = new List<CompositionDiagnostic>();
        foreach (var (branch, source, _) in branches)
        {
            if (branch.AnchorFloor <= 0 || branch.AnchorFloor >= mainTime.Times.Length)
                throw Error("branch.anchor.invalid",
                    $"Branch '{branch.Name}' has an invalid anchor floor {branch.AnchorFloor}.", branch);

            Timeline original = ReadTimeline(source, $"branch '{branch.Name}'");
            double target = mainTime.Times[branch.AnchorFloor];
            // AnchorFirstHit aligns the first playable floor instead of the starting pivot, so an
            // imported standalone chart is not delayed by its opening sweep. A pivot-only branch
            // has no first hit and keeps the pivot alignment.
            int alignFloor = branch.StartMode == BranchStartMode.AnchorFirstHit && original.Times.Length > 1 ? 1 : 0;
            double shift = target - original.Times[alignFloor];
            double[] shifted = original.Times.Select(time => time + shift).ToArray();
            int collisions = DelayCollisions(shifted, mainTime.Times, options.KeepBpm, branch);
            if (collisions > 0)
                collisionDiagnostics.Add(new(CompositionSeverity.Information, "branch.time.collision",
                    $"{collisions} branch hits were delayed by 1 ms to insert separate midspins.", branch.Id, branch.AnchorFloor));
            prepared.Add((branch, source, original, shifted));
        }

        double firstSource = prepared.Min(item => item.Times[0]);
        // Floor zero is the branch's starting pivot, just like the main chart's floor zero.
        // Keep its visual timestamp, but never insert a gameplay input for it.
        double[] hitTimes = prepared.SelectMany(item => item.Times.Skip(1)).Distinct()
            .Where(time => time >= mainTime.Times[options.EarliestStartFloor] - TimeTolerance)
            .Order().ToArray();

        var (result, actions, decorations, floorMap, anchors, insertedContinuations) =
            InsertMidspinsAtOriginalBpm(main, mainTime, hitTimes, options);

        Timeline mergedTime = ReadTimeline(ToLevel(result), "merged chart");
        for (int i = 0; i < floorMap.Length; i++)
        {
            if (!SameTime(mainTime.Times[i], mergedTime.Times[floorMap[i]]))
                throw Error("branch.merge.main-time", $"Midspin insertion changed the time of main floor {i}.");
            if (options.KeepBpm && !SameBpm(mainTime.Bpms[i], mergedTime.Bpms[floorMap[i]]))
                throw Error("branch.merge.main-bpm", $"Midspin insertion changed the BPM at main floor {i}.");
        }
        foreach (var (time, floor) in anchors)
            if (!mergedTime.Floors[floor].MidSpin || !SameTime(time, mergedTime.Times[floor]))
                throw Error("branch.merge.anchor", $"Could not place a midspin at music time {time:F6} s.");

        string prefix = ChooseTagPrefix(actions, decorations);
        string allTiles = prefix + "all";
        if (!options.FadeOnPass)
        {
            double angle = Math.Min(0, firstSource - mergedTime.Times[0]) * mergedTime.Bpms[0] * 3;
            actions.Add(VisibilityEvent(0, allTiles, angle, false));
        }

        int tileCount = floorMap.Length;
        Tile[] mainTiles = ReadTiles(main, tileCount, mainTime.Floors, readIcons: false);
        int generated = 0;
        int generatedMoves = 0;
        var placements = new Dictionary<string, BranchPlacement>(prepared.Count);
        for (int part = 0; part < prepared.Count; part++)
        {
            var (branch, source, original, times) = prepared[part];
            Tile[] tiles = ReadTiles(source, original.Times.Length, original.Floors, compact: true);
            Point origin = mainTiles[branch.AnchorFloor].Position;
            int placementFloor = floorMap[branch.AnchorFloor];
            bool animate = options.AnimateBranchPlanets || options.CameraFollow || branch.Merge.CameraFollow;
            BranchVisual visual = new(main, branch, origin, tiles[0].Position, placementFloor,
                $"{prefix}planets_{part + 1}", options.CameraFollow || branch.Merge.CameraFollow);
            placements.Add(branch.Id, new(placementFloor, origin.X, origin.Y)
                { PlanetTag = animate ? visual.PlanetTag : null, FirstHitFloor = times.Length > 1 ? HitLocation(1).Floor : -1 });
            for (int i = 0; i < tiles.Length; i++)
            {
                double time = times[i];
                var location = HitLocation(i);
                string tag = $"{prefix}{part + 1}_{i}";
                bool hideOnPass = branch.Merge.FadeOnPass || options.FadeOnPass;
                decorations.Add(CreateBranchObject(visual, branch, tiles[i], location.Floor, i,
                    hideOnPass ? tag : $"{allTiles} {tag}"));
                generated++;

                var visibility = !hideOnPass ? location : i + 1 < times.Length ? HitLocation(i + 1) :
                    LocateEvent(mergedTime, BranchEndTime(time, original.Bpms[i]));
                actions.Add(VisibilityEvent(visibility.Floor, tag, visibility.Angle, !hideOnPass));
                generatedMoves++;
            }
            if (animate)
            {
                int before = decorations.Count;
                generatedMoves += AddBranchPlanets(visual, branch, tiles, original, times, mergedTime, actions, decorations);
                generated += decorations.Count - before;
            }

            (int Floor, double Angle) HitLocation(int index) =>
                anchors.TryGetValue(times[index], out int anchor) ? (anchor, 0d) : LocateEvent(mergedTime, times[index]);
        }

        return Result(result, floorMap, anchors, main, branches.Sum(input => input.FloorCount),
            anchors.Values.Distinct().Count(), insertedContinuations, generated, generatedMoves,
            collisionDiagnostics) with { BranchPlacements = placements };
    }

    private static BranchCompositionResult ComposeByFloor(
        Level main,
        IReadOnlyList<BranchInput> branches,
        BranchCompositionOptions options)
    {
        if (branches.Count == 0)
            return EmptyResult(main);

        int mainCount = main.angles.Count + 1;
        int startFloor = Math.Max(options.EarliestStartFloor, branches.Min(input => input.Branch.AnchorFloor));
        int total = branches.Sum(input => input.FloorCount);
        int slots = Math.Max(0, mainCount - startFloor);
        if (total > slots)
            throw Error("branch.floor.slots",
                $"The branches need {total} floors, but only {slots} main floors remain from floor {startFloor}.");

        bool[] insert = new bool[mainCount];
        int inputSlot = startFloor;
        foreach (var input in branches)
        {
            // Keep each branch's existing slots and timing. Its first slot shows the pivot only.
            Array.Fill(insert, true, inputSlot + 1, input.FloorCount - 1);
            inputSlot += input.FloorCount;
        }
        var (result, actions, decorations, floorMap, midspinMap) = BuildFloorResult(main, insert,
            options.HidePlayableTrack);
        Timeline? mergedTime = options.AnimateBranchPlanets || options.CameraFollow || options.FadeOnPass ||
            branches.Any(input => input.Branch.Merge.CameraFollow || input.Branch.Merge.FadeOnPass)
            ? ReadTimeline(ToLevel(result), "merged chart") : null;
        string prefix = ChooseTagPrefix(actions, decorations);
        Tile[] mainTiles = ReadTiles(main, mainCount, readIcons: false);
        var placements = new Dictionary<string, BranchPlacement>(branches.Count);
        int slot = 0, generated = 0, generatedMoves = 0;
        for (int part = 0; part < branches.Count; part++)
        {
            var (branch, source, count) = branches[part];
            bool animate = options.AnimateBranchPlanets || options.CameraFollow || branch.Merge.CameraFollow;
            bool hideOnPass = branch.Merge.FadeOnPass || options.FadeOnPass;
            Timeline? original = animate || hideOnPass ? ReadTimeline(source, $"branch '{branch.Name}'") : null;
            Tile[] tiles = ReadTiles(source, count, original?.Floors, compact: true);
            Point origin = mainTiles[startFloor + slot].Position;
            int placementFloor = floorMap[startFloor + slot];
            BranchVisual visual = new(main, branch, origin, tiles[0].Position, placementFloor,
                $"{prefix}planets_{part + 1}", options.CameraFollow || branch.Merge.CameraFollow);
            placements.Add(branch.Id, new(placementFloor, origin.X, origin.Y)
                { PlanetTag = animate ? visual.PlanetTag : null, FirstHitFloor = count > 1 ? midspinMap[startFloor + slot + 1] : -1 });
            if (animate && mergedTime is not null && original is not null)
            {
                double[] times = new double[count];
                for (int i = 0; i < count; i++)
                    times[i] = mergedTime.Times[i == 0 ? placementFloor : midspinMap[startFloor + slot + i]];
                int before = decorations.Count;
                generatedMoves += AddBranchPlanets(visual, branch, tiles, original, times, mergedTime, actions, decorations);
                generated += decorations.Count - before;
            }
            for (int i = 0; i < tiles.Length; i++, slot++)
            {
                string tag = $"{prefix}{part + 1}_{i}";
                int anchor = i == 0 ? placementFloor : midspinMap[startFloor + slot];
                decorations.Add(CreateBranchObject(visual, branch, tiles[i], anchor, i, tag));
                generated++;
                if (hideOnPass && mergedTime is not null && original is not null)
                {
                    var visibility = i + 1 < tiles.Length ? (Floor: midspinMap[startFloor + slot + 1], Angle: 0d)
                        : LocateEvent(mergedTime, BranchEndTime(mergedTime.Times[anchor], original.Bpms[i]));
                    actions.Add(VisibilityEvent(visibility.Floor, tag, visibility.Angle, false));
                    generatedMoves++;
                }
            }
        }

        var anchors = new Dictionary<double, int>();
        return Result(result, floorMap, anchors, main, total,
            (total - branches.Count) * 2, 0, generated, generatedMoves, []) with { BranchPlacements = placements };
    }

    private static BranchCompositionResult EmptyResult(Level main)
    {
        JObject result = (JObject)main.root.DeepClone();
        int floors = main.angles.Count + 1;
        int[] map = Enumerable.Range(0, floors).ToArray();
        return new(result, map, new Dictionary<double, int>(),
            new CompositionStatistics(floors, floors, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), []);
    }

    private static BranchCompositionResult Result(JObject chart, int[] floorMap,
        IReadOnlyDictionary<double, int> anchors, Level main, int branchFloors,
        int insertedMidspins, int insertedContinuations, int generated,
        int generatedMoves, IReadOnlyList<CompositionDiagnostic> diagnostics)
    {
        int before = main.angles.Count + 1;
        int after = ((JArray)chart["angleData"]!).Count + 1;
        var stats = new CompositionStatistics(before, after,
            branchFloors, insertedMidspins, insertedContinuations,
            Math.Max(0, after - before), 0, main.actions.Count,
            main.root["decorations"] is JArray originalDecorations ? originalDecorations.Count : 0,
            CountModEvents(main.root), generated, generatedMoves);
        return new(chart, floorMap, anchors, stats, diagnostics);
    }

    private static int CountModEvents(JObject root) =>
        (root["sharpFaiMods"] as JObject)?["events"] is JArray events ? events.Count : 0;

    private static void ValidateOptions(BranchCompositionOptions options)
    {
        if (options.EarliestStartFloor < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "The earliest start floor must be at least 1.");
    }

    private static BranchInput[] ReadBranches(IReadOnlyList<BranchCompositionSource> branches)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var inputs = new BranchInput[branches.Count];
        for (int i = 0; i < branches.Count; i++)
        {
            BranchCompositionSource branch = branches[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(branch.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(branch.Name);
            if (!ids.Add(branch.Id))
                throw Error("branch.id.duplicate", $"Branch id '{branch.Id}' is duplicated.", branch);
            if (!branch.AnchorValid)
                throw Error("branch.anchor.detached", $"Branch '{branch.Name}' no longer has a valid main-floor anchor.", branch);
            if (!double.IsFinite(branch.Merge.Opacity) || branch.Merge.Opacity is < 0 or > 100)
                throw Error("branch.opacity.invalid", $"Branch '{branch.Name}' has an invalid opacity.", branch);
            if (!double.IsFinite(branch.PositionX) || !double.IsFinite(branch.PositionY))
                throw Error("branch.position.invalid", $"Branch '{branch.Name}' has an invalid position.", branch);
            if (!double.IsFinite(branch.Rotation))
                throw Error("branch.rotation.invalid", $"Branch '{branch.Name}' has an invalid rotation.", branch);
            if (branch.RelativeTo is not (null or "Tile" or "Global" or "RedPlanet" or "BluePlanet" or "GreenPlanet"
                or "Camera" or "CameraAspect"))
                throw Error("branch.relative-to.invalid", $"Branch '{branch.Name}' has an invalid decoration origin.", branch);
            if (!double.IsFinite(branch.Scale) || branch.Scale is < 1 or > 1000)
                throw Error("branch.scale.invalid", $"Branch '{branch.Name}' has an invalid scale.", branch);
            if (!double.IsFinite(branch.Opacity) || branch.Opacity is < 0 or > 100)
                throw Error("branch.presentation-opacity.invalid",
                    $"Branch '{branch.Name}' has an invalid presentation opacity.", branch);
            if (branch.Source["sharpFaiBranches"] is not null || branch.Source["sharpFaiAuthoring"] is not null)
                throw Error("branch.source.nested", $"Branch '{branch.Name}' contains nested branch data.", branch);
            Level level = ToLevel(branch.Source);
            int count = FloorCount(level);
            level.PutSetting("countdownTicks", 1);
            inputs[i] = new(branch, level, count);
        }
        return inputs;
    }

    private sealed record BranchInput(BranchCompositionSource Branch, Level Level, int FloorCount);

    private static Level ToLevel(JObject root) =>
        new(root.ToObject<Dictionary<string, object>>()
            ?? throw new ArgumentException("The chart root could not be converted to a level."));

    private static int FloorCount(Level level)
    {
        if (level.root["settings"] is not JObject)
            throw Error("branch.source.settings", "The chart is missing its settings object.");
        if (level.angles is null)
            throw Error("branch.source.angles", "The chart is missing angleData/pathData.");
        if (level.angles.Any(angle => !double.IsFinite(angle)))
            throw Error("branch.source.angle-value", "The chart contains a non-finite tile angle.");
        if (level.angles.Count > 0 && level.angles[0] == Midspin)
            throw Error("branch.source.first-midspin", "The first tile cannot be a midspin.");
        return level.angles.Count + 1;
    }

    private static int DelayCollisions(double[] times, double[] mainTimes, bool allowExtension,
        BranchCompositionSource branch)
    {
        int delayed = 0;
        double previousOriginal = double.NegativeInfinity;
        for (int i = 1; i < times.Length; i++)
        {
            double time = times[i];
            int near = AtOrBefore(mainTimes, time);
            if (near + 1 < mainTimes.Length && Math.Abs(mainTimes[near + 1] - time) < Math.Abs(mainTimes[near] - time))
                near++;
            if (!allowExtension && time > mainTimes[^1] && !SameTime(time, mainTimes[^1]))
                throw Error("branch.time.after-main", $"Branch '{branch.Name}' ends after the main chart.", branch);
            if (SameTime(time, mainTimes[near]))
            {
                times[i] = time + CollisionDelay;
                delayed++;
            }
            if (i > 0 && time != previousOriginal && times[i] <= times[i - 1])
                throw Error("branch.time.collision-order",
                    $"The 1 ms collision delay would reorder hits in branch '{branch.Name}' at floor {i}.", branch,
                    sourceFloor: i);
            previousOriginal = time;
        }
        return delayed;
    }

    private static (JObject Result, JArray Actions, JArray Decorations, int[] FloorMap,
        Dictionary<double, int> Anchors, int Continuations) InsertMidspinsAtOriginalBpm(
        Level main, Timeline timeline, double[] hits, BranchCompositionOptions options)
    {
        int lastFloor = timeline.Times.Length - 1;
        var floorMap = new int[lastFloor + 1];
        var angles = new JArray();
        var anchors = new Dictionary<double, int>();
        var offsetSpeeds = main.actions.OfType<JObject>().Where(item =>
                item.Value<bool?>("active") != false && item.Value<string>("eventType") == "SetSpeed" &&
                (item.Value<double?>("angleOffset") ?? 0) != 0)
            .Select(item => item.Value<int>("floor")).ToHashSet();
        int hit = 0, continuations = 0;
        for (int floor = 0; floor <= lastFloor; floor++)
        {
            floorMap[floor] = angles.Count;
            double start = timeline.Times[floor];
            double end = floor == lastFloor ? double.PositiveInfinity : timeline.Times[floor + 1];
            if (hit == hits.Length || hits[hit] >= end)
            {
                if (floor < lastFloor)
                    angles.Add(main.angleData[floor].DeepClone());
                continue;
            }

            var state = timeline.Floors[floor];
            if (floor == 0 || state.MidSpin || state.NumPlanets != 2 || state.ExtraBeats != 0 ||
                state.HoldLength >= 0 || offsetSpeeds.Contains(floor))
                throw options.KeepBpm
                    ? Error("branch.time.keep-bpm", $"Cannot split main floor {floor} without changing BPM (special timing event or three planets).")
                    : Error("branch.time.unsafe-split", $"Cannot split main floor {floor} at {hits[hit]:F6} s (special timing event or three planets).");
            if (hits[hit] <= start)
                throw Error("branch.time.unresolved",
                    $"A branch timestamp could not be placed after main floor {floor}.");

            double bpm = timeline.Bpms[floor];
            double direction = state.IsCCW ? -1 : 1;
            double entry = state.EntryAngle;
            double time = start;
            bool extended = floor == lastFloor;
            while (hit < hits.Length && hits[hit] < end)
            {
                if (extended)
                    while (hits[hit] - time >= 120 / bpm)
                        AppendSlice(time + 60 / bpm, foldBack: false);
                double target = hits[hit];
                AppendSlice(target, foldBack: true);
                do { anchors.Add(hits[hit++], angles.Count); }
                while (hit < hits.Length && hits[hit] < end && SameTime(hits[hit], target));
                angles.Add(Midspin);
            }

            if (extended)
                AppendSlice(time + 60 / bpm, foldBack: false);
            else
                angles.Add(main.angleData[floor].DeepClone());

            void AppendSlice(double until, bool foldBack)
            {
                double exit = entry + direction * (until - time) * bpm * GamePi / 60;
                angles.Add(Wrap(90 - exit * 180 / GamePi));
                entry = exit + (foldBack ? 0 : GamePi);
                time = until;
                if (!foldBack)
                    continuations++;
            }
        }

        var (result, actions, decorations) = RemapLevel(main, angles, floorMap, options.HidePlayableTrack);
        return (result, actions, decorations, floorMap, anchors, continuations);
    }

    private static (JObject Result, JArray Actions, JArray Decorations, int[] FloorMap, int[] MidspinMap)
        BuildFloorResult(Level main, bool[] insert, bool hideOverlayTiles)
    {
        int[] floorMap = new int[insert.Length];
        int[] midspinMap = new int[insert.Length];
        Array.Fill(midspinMap, -1);
        var angles = new JArray();
        for (int floor = 0; floor < insert.Length; floor++)
        {
            if (insert[floor])
            {
                midspinMap[floor] = angles.Count;
                angles.Add(Midspin);
                angles.Add(Midspin);
            }
            floorMap[floor] = angles.Count;
            if (floor < main.angles.Count)
                angles.Add(main.angleData[floor].DeepClone());
        }
        var (result, actions, decorations) = RemapLevel(main, angles, floorMap, hideOverlayTiles);
        return (result, actions, decorations, floorMap, midspinMap);
    }

    private static (JObject Result, JArray Actions, JArray Decorations) RemapLevel(
        Level main, JArray angles, int[] floorMap, bool hideOverlayTiles)
    {
        JObject result = (JObject)main.root.DeepClone();
        result.Remove("pathData");
        result["angleData"] = angles;
        JArray actions = EventList(result, "actions");
        JArray decorations = EventList(result, "decorations");
        RemapEvents(actions, floorMap, angles.Count);
        RemapEvents(decorations, floorMap, angles.Count);
        RemapModAnchors(result, floorMap, angles.Count);
        if (hideOverlayTiles)
        {
            var settings = (JObject)result["settings"]!;
            string prefix = ChooseTagPrefix(actions, decorations, "sharpfai_main_track_");
            string tag = prefix + "copy";
            Tile[] original = ReadTiles(main, floorMap.Length);
            for (int i = 0; i < original.Length; i++)
            {
                JObject copy = CreateObject(original[i], original[i].Position, floorMap[i], tag,
                    original[i].Opacity);
                copy["syncFloorDepth"] = true;
                copy["trackIconOutlines"] = settings.Value<bool?>("floorIconOutlines") ?? false;
                decorations.Add(copy);
            }
            foreach (JObject move in actions.OfType<JObject>()
                         .Where(item => item.Value<string>("eventType") == "MoveTrack" &&
                             item["opacity"] is { Type: not JTokenType.Null }))
                move["opacity"] = 0;
            for (int floor = 0; floor <= angles.Count; floor++)
                actions.Add(new JObject
                {
                    ["floor"] = floor, ["eventType"] = "PositionTrack", ["opacity"] = 0, ["justThisTile"] = true,
                });
        }
        return (result, actions, decorations);
    }

    private static void RemapModAnchors(JObject root, int[] map, int lastFloor)
    {
        if (root["sharpFaiMods"] is not JObject mods || mods["events"] is not JArray events)
            return;
        foreach (JObject item in events.OfType<JObject>())
        {
            if (item["anchor"] is not JObject anchor)
                continue;
            int floor = anchor.Value<int?>("floor") ?? 0;
            if ((uint)floor >= (uint)map.Length)
                throw Error("branch.remap.mod-anchor", $"A Mod event has invalid main floor {floor}.");
            anchor["floor"] = map[floor];
        }
    }

    private static void RemapEvents(JArray events, int[] map, int lastFloor)
    {
        foreach (JToken token in events)
        {
            if (TwirlEventToken.TryGetFloor(token, out int compactFloor))
            {
                if ((uint)compactFloor >= (uint)map.Length)
                    throw Error("branch.remap.twirl", $"A compact Twirl has invalid main floor {compactFloor}.");
                TwirlEventToken.Move((JRaw)token, map[compactFloor]);
                continue;
            }
            if (token is not JObject item)
                continue;
            int floor = item.Value<int?>("floor") ?? 0;
            if ((uint)floor >= (uint)map.Length)
                throw Error("branch.remap.floor",
                    $"{item.Value<string>("eventType")} has invalid main floor {floor}.");
            foreach (JProperty property in item.Properties())
            {
                if (!TryReadReference(property.Value, out int offset, out string kind))
                    continue;
                int origin = ReferenceOrigin(kind, floor, map.Length - 1);
                long target = (long)origin + offset;
                long mapped = target < 0 ? target :
                    target >= map.Length ? lastFloor + target - (map.Length - 1) : map[(int)target];
                int newOrigin = ReferenceOrigin(kind, map[floor], lastFloor);
                ((JArray)property.Value)[0] = mapped - newOrigin;
            }
            if (item.Value<string>("eventType") == "RepeatEvents" &&
                item.Value<string>("repeatType") == "Floor" && item.Value<bool?>("active") != false)
                RemapRepeat(item, floor, map);
            if (item["floor"] is not null)
                item["floor"] = map[floor];
        }
    }

    private static void RemapRepeat(JObject item, int floor, int[] map)
    {
        int count = Math.Max(0, item.Value<int?>("floorCount") ?? 0);
        int gap = item.Value<int?>("gapLength") ?? 1;
        if (count == 0 || gap <= 0)
            return;
        int validCount = Math.Min(count, (map.Length - 1 - floor) / gap);
        if (validCount == 0)
        {
            item["floorCount"] = 0;
            return;
        }
        int mappedGap = map[floor + gap] - map[floor];
        for (int i = 2; i <= validCount; i++)
            if (map[floor + i * gap] - map[floor] != (long)i * mappedGap)
                throw Error("branch.remap.repeat",
                    $"Floor-based RepeatEvents at main floor {floor} crosses the insertion boundary with a non-uniform gap.");
        item["gapLength"] = mappedGap;
        item["floorCount"] = validCount;
    }

    private static bool TryReadReference(JToken? token, out int offset, out string kind)
    {
        offset = 0;
        kind = "ThisTile";
        if (token is not JArray { Count: 2 } array || array[0].Type != JTokenType.Integer ||
            array[1].Type != JTokenType.String ||
            array[1].Value<string>() is not ("Start" or "End" or "ThisTile"))
            return false;
        offset = array[0].Value<int>();
        kind = array[1].Value<string>()!;
        return true;
    }

    private static int ReferenceOrigin(string kind, int floor, int last) => kind switch
    {
        "Start" => 0,
        "End" => last,
        _ => floor,
    };

    private static JArray EventList(JObject level, string name)
    {
        if (level[name] is JArray array)
            return array;
        if (level[name] is { Type: not JTokenType.Null })
            throw Error("branch.source.events", $"The chart's {name} must be an array.");
        var created = new JArray();
        level[name] = created;
        return created;
    }

    private static string ChooseTagPrefix(JArray actions, JArray decorations,
        string prefix = "sharpfai_branch_")
    {
        string[] tags = actions.Concat(decorations).OfType<JObject>()
            .SelectMany(item => (item.Value<string>("tag") ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        while (tags.Any(tag => tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            prefix += "_";
        return prefix;
    }

    private static JObject VisibilityEvent(int floor, string tag, double angleOffset, bool visible) => new()
    {
        ["floor"] = floor,
        ["eventType"] = "MoveDecorations",
        ["tag"] = tag,
        ["duration"] = 0,
        ["angleOffset"] = angleOffset,
        ["visible"] = visible,
        ["positionOffset"] = new JArray(JValue.CreateNull(), JValue.CreateNull()),
        ["parallaxOffset"] = new JArray(JValue.CreateNull(), JValue.CreateNull()),
        ["ease"] = "Linear",
        ["eventTag"] = "",
    };

    private static bool SameTime(double first, double second) => Math.Abs(first - second) <= TimeTolerance;
    private static bool SameBpm(double first, double second) => Math.Abs(first - second) <= 0.0001;

    private static int AtOrBefore(IReadOnlyList<double> times, double time)
    {
        int lo = 0, hi = times.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (times[mid] <= time) lo = mid + 1;
            else hi = mid;
        }
        return Math.Max(0, lo - 1);
    }

    private static (int Floor, double Angle) LocateEvent(Timeline timeline, double time)
    {
        int floor = AtOrBefore(timeline.Times, time);
        return (floor, (time - timeline.Times[floor]) * timeline.Bpms[floor] * 3);
    }

    private static Timeline ReadTimeline(Level level, string label)
    {
        var settings = (JObject)level.root["settings"]!;
        double bpm = settings.Value<double?>("bpm") ?? 0;
        if (!(bpm > 0) || !double.IsFinite(bpm))
            throw Error("branch.timing.bpm", $"A positive BPM is required for the {label}.");
        var floors = FloorTimingCalculator.Calculate(level);
        double origin = (settings.Value<double?>("offset") ?? 0) / 1000;
        if (settings.Value<bool?>("separateCountdownTime") != false)
            origin -= Math.Max(1, settings.Value<int?>("countdownTicks") ?? 4) * 60 / bpm;
        var times = new double[floors.Count];
        var bpms = new double[floors.Count];
        for (int i = 0; i < times.Length; i++)
        {
            times[i] = origin + floors[i].EntryTime;
            bpms[i] = bpm * floors[i].Speed;
            if (!double.IsFinite(times[i]) || !double.IsFinite(bpms[i]) || bpms[i] <= 0 ||
                (i > 0 && times[i] < times[i - 1]))
                throw Error("branch.timing.invalid", $"Invalid timing at floor {i} in the {label}.");
        }
        return new Timeline(floors, times, bpms);
    }

    private static Tile[] ReadTiles(Level level, int count,
        IReadOnlyList<FloorTimingCalculator.FloorData>? timing = null, bool compact = false, bool readIcons = true)
    {
        var tracks = level.actions.OfType<JObject>()
            .Where(item => item.Value<bool?>("active") != false)
            .ToLookup(item => item.Value<int?>("floor") ?? 0);
        var tiles = new Tile[count];
        Point position = default;
        double incoming = 0;
        double radius = 1;
        double holdDistance = 0;
        for (int i = 0; i < count; i++)
        {
            foreach (JObject item in tracks[i])
            {
                var disabled = item["disabled"] as JObject;
                if (item.Value<string>("eventType") is "ScaleRadius" or "PlanetRadius" &&
                    disabled?.Value<bool?>("scale") != true && item.Value<double?>("scale") is double scale &&
                    double.IsFinite(scale))
                    radius = Math.Max(0, scale / 100);
            }
            if (i > 0)
            {
                double radians = incoming * Math.PI / 180;
                double spacing = compact ? 1 : radius + holdDistance;
                position += new Point(Math.Cos(radians) * spacing, Math.Sin(radians) * spacing);
            }
            holdDistance = 0;
            foreach (JObject item in tracks[i])
            {
                if (item.Value<string>("eventType") != "Hold")
                    continue;
                var hold = (timing ??= FloorTimingCalculator.Calculate(level))[i];
                if (hold.HoldLength < 0 || Math.Abs(Math.IEEERemainder(hold.ExitAngle - hold.EntryAngle, Math.Tau)) <= 1e-5)
                    continue;
                double distance = (item["disabled"] as JObject)?.Value<bool?>("distanceMultiplier") == true
                    ? 100 : item.Value<double?>("distanceMultiplier") ?? 100;
                holdDistance = (2 * hold.HoldLength + 1) * (double.IsFinite(distance) ? Math.Max(0, distance / 100) : 1);
            }
            double raw = i < level.angles.Count ? level.angles[i] : incoming;
            bool midspin = raw == Midspin;
            double outgoing = Wrap(midspin ? incoming + 180 : raw);
            tiles[i] = new Tile(position, incoming, midspin ? 180 : Wrap(180 + incoming - outgoing),
                midspin, default, null);
            incoming = outgoing;
        }

        var settings = (JObject)level.root["settings"]!;
        List<Floor>? iconFloors = null;
        double[]? iconBpms = null;
        if (readIcons)
        {
            FloorCoreEvents coreEvents = FloorCoreEvents.Read(level);
            timing ??= FloorTimingCalculator.Calculate(level, coreEvents);
            double baseBpm = settings.Value<double?>("bpm") ?? 120;
            if (!double.IsFinite(baseBpm) || baseBpm <= 0) baseBpm = 120;
            iconBpms = timing.Select(floor => floor.Speed * baseBpm).ToArray();
            iconFloors = level.CreatePlaybackFloors(coreEvents);
            LevelUtils.ApplyPlaybackFloorIcons(iconFloors, coreEvents, iconBpms,
                timing.Select(floor => floor.NumPlanets).ToArray(), baseBpm);
        }

        Appearance continuing = ReadAppearance(settings,
            new("Single", "debb7b", "ffffff", 2, "Standard"));
        Point continuingOffset = default;
        double continuingRotation = 0;
        Point continuingScale = new(100, 100);
        double continuingOpacity = 100;
        for (int i = 0; i < count; i++)
        {
            Point offset = continuingOffset;
            double rotation = continuingRotation;
            Point scale = continuingScale;
            double opacity = continuingOpacity;
            Appearance appearance = continuing;
            Tile tile = tiles[i];
            foreach (JObject item in tracks[i])
            {
                bool onlyThis = item.Value<bool?>("justThisTile") == true;
                var disabled = item["disabled"] as JObject;
                switch (item.Value<string>("eventType"))
                {
                    case "PositionTrack" when item.Value<bool?>("editorOnly") != true:
                        if (disabled?.Value<bool?>("positionOffset") != true &&
                            item["positionOffset"] is JArray { Count: 2 } delta)
                        {
                            Point displacement = ReadPoint(delta, default);
                            if (TryReadReference(item["relativeTo"], out int n, out string kind))
                            {
                                int target = (int)Math.Clamp(
                                    (long)ReferenceOrigin(kind, i, count - 1) + n, 0, count - 1);
                                if (target != i)
                                    displacement += tiles[target].Position - tile.Position - continuingOffset;
                            }
                            offset += displacement;
                            if (!onlyThis) continuingOffset += displacement;
                        }
                        if (disabled?.Value<bool?>("rotation") != true &&
                            item.Value<double?>("rotation") is double angle)
                        {
                            rotation = angle;
                            if (!onlyThis) continuingRotation = angle;
                        }
                        if (disabled?.Value<bool?>("scale") != true)
                        {
                            if (item["scale"] is JArray { Count: 2 } scaleValues)
                            {
                                scale = ReadPoint(scaleValues, scale);
                                if (!onlyThis) continuingScale = ReadPoint(scaleValues, continuingScale);
                            }
                            else if (item["scale"] is { Type: JTokenType.Float or JTokenType.Integer } uniform)
                            {
                                double factor = uniform.Value<double>();
                                scale = new Point(factor, factor);
                                if (!onlyThis) continuingScale = scale;
                            }
                        }
                        if (item.Value<double?>("opacity") is double alpha &&
                            disabled?.Value<bool?>("opacity") != true)
                        {
                            opacity = alpha;
                            if (!onlyThis) continuingOpacity = alpha;
                        }
                        break;
                    case "ChangeTrack":
                    case "ColorTrack":
                        appearance = ReadAppearance(item, appearance);
                        if (!onlyThis) continuing = ReadAppearance(item, continuing);
                        break;
                }
            }
            // AddObject has its own enum. Only serialize icons it can represent.
            Floor? sourceFloor = iconFloors?[i];
            FloorIcon icon = sourceFloor?.icon ?? FloorIcon.None;
            string? decorationIcon = icon is FloorIcon.Snail or FloorIcon.DoubleSnail or FloorIcon.Rabbit or
                FloorIcon.DoubleRabbit or FloorIcon.Swirl or FloorIcon.Checkpoint or FloorIcon.HoldArrowShort or
                FloorIcon.HoldArrowLong or FloorIcon.MultiPlanetTwo or FloorIcon.MultiPlanetThreeMore or FloorIcon.Portal
                ? icon.ToString() : null;
            // Playable tiles bake their heading into the mesh. AddObject rotates its local mesh instead.
            // Its clockwise UV angle must compensate for that rotation to preserve the source icon's facing.
            double sourceUvAngle = icon == FloorIcon.Swirl ? sourceFloor!.iconAngle * 180 / Math.PI : 0;
            double iconAngle = decorationIcon is null ? 0 : Wrap(-sourceUvAngle - tile.Rotation);
            tiles[i] = tile with
            {
                Position = tile.Position + offset,
                Rotation = Wrap(tile.Rotation + rotation),
                Appearance = appearance,
                Icon = decorationIcon,
                IconBpm = iconBpms?[i] ?? 100,
                Scale = scale,
                IconAngle = iconAngle,
                IconFlipped = sourceFloor?.iconFlipped == true,
                RedSwirl = sourceFloor?.swirlRed == true,
                Opacity = opacity,
            };
        }
        return tiles;
    }

    private static JObject CreateBranchObject(BranchVisual visual, BranchCompositionSource branch, Tile tile,
        int hitFloor, int branchFloor, string tag)
    {
        Point local = visual.LocalPosition(tile.Position);
        Point position = visual.Offset + local;
        double rotation = Wrap(tile.Rotation + branch.Rotation);
        Point pivot = default;
        if (visual.Screen)
        {
            // Keep all screen-relative tiles on one anchor, with world-unit geometry in the pivot.
            // A shared parallax-offset event can then scroll the branch without stretching the track.
            Point unrotated = Rotate(local, -rotation) * visual.TileSpacing;
            double sx = tile.Scale.X * visual.MeshScale, sy = tile.Scale.Y * visual.MeshScale;
            pivot = new(sx == 0 ? 0 : unrotated.X / sx, sy == 0 ? 0 : unrotated.Y / sy);
            position = visual.Offset - pivot;
            tag += " " + visual.TileTag;
        }
        double opacity = tile.Opacity * branch.Merge.Opacity * branch.Opacity / 10000;
        JObject decoration = CreateObject(tile with { Rotation = rotation }, position,
            branch.RelativeTo == "Tile" ? visual.Floor : hitFloor, tag, opacity, visual.MeshScale);
        decoration["relativeTo"] = branch.RelativeTo ?? "Global";
        // Earlier floors draw above later floors, including when all tiles share a decoration anchor.
        decoration["depth"] = 50 + Math.Min(branchFloor, short.MaxValue - 50);
        decoration["lockScale"] = visual.Screen;
        if (visual.Screen)
        {
            decoration["pivotOffset"] = Vector(pivot);
            decoration["parallax"] = new JArray(100, 100);
        }
        return decoration;
    }

    private static JObject CreateObject(Tile tile, Point position, int floor, string tag,
        double opacity, double scaleFactor = 1) => new()
    {
        ["floor"] = floor,
        ["eventType"] = "AddObject",
        ["objectType"] = "Floor",
        ["planetColorType"] = "DefaultRed",
        ["planetColor"] = "ff0000",
        ["planetTailColor"] = "ff0000",
        ["trackType"] = tile.Midspin ? "Midspin" : "Normal",
        ["trackAngle"] = tile.TrackAngle,
        ["trackColorType"] = tile.Appearance.ColorType,
        ["trackColor"] = tile.Appearance.Color,
        ["secondaryTrackColor"] = tile.Appearance.SecondaryColor,
        ["trackColorAnimDuration"] = tile.Appearance.AnimDuration,
        ["trackOpacity"] = opacity,
        ["trackStyle"] = tile.Appearance.Style,
        ["trackIcon"] = tile.Icon ?? "None",
        ["trackIconAngle"] = tile.IconAngle,
        ["trackIconFlipped"] = tile.IconFlipped,
        ["trackRedSwirl"] = tile.RedSwirl,
        ["trackGraySetSpeedIcon"] = false,
        ["trackSetSpeedIconBpm"] = tile.IconBpm,
        ["trackGlowEnabled"] = false,
        ["trackGlowColor"] = "ffffff",
        ["trackIconOutlines"] = false,
        ["relativeTo"] = "Global",
        ["position"] = new JArray(Math.Round(position.X, 6), Math.Round(position.Y, 6)),
        ["pivotOffset"] = new JArray(0, 0),
        ["rotation"] = tile.Rotation,
        ["scale"] = new JArray(tile.Scale.X * scaleFactor, tile.Scale.Y * scaleFactor),
        ["lockRotation"] = false,
        ["lockScale"] = false,
        ["depth"] = 50,
        ["syncFloorDepth"] = false,
        ["parallax"] = new JArray(0, 0),
        ["parallaxOffset"] = new JArray(0, 0),
        ["tag"] = tag,
    };

    private static Appearance ReadAppearance(JObject item, Appearance prior) => new(
        item.Value<string>("trackColorType") is "Single" or "Glow" or "Blink" or "Switch" or "Rainbow" or "Volume"
            ? item.Value<string>("trackColorType")!
            : prior.ColorType,
        item.Value<string>("trackColor") ?? prior.Color,
        item.Value<string>("secondaryTrackColor") ?? prior.SecondaryColor,
        item.Value<double?>("trackColorAnimDuration") ?? prior.AnimDuration,
        item.Value<string>("trackStyle") ?? prior.Style);

    private static Point ReadPoint(JArray array, Point fallback) =>
        new(array[0].Value<double?>() ?? fallback.X, array[1].Value<double?>() ?? fallback.Y);

    private static Point Rotate(Point point, double degrees)
    {
        (double sin, double cos) = Math.SinCos(degrees * Math.PI / 180);
        return new(point.X * cos - point.Y * sin, point.X * sin + point.Y * cos);
    }

    private static double Wrap(double angle) => (angle % 360 + 360) % 360;

    private static CompositionException Error(string code, string message,
        BranchCompositionSource? branch = null, int? sourceFloor = null) => new(
    [
        new(CompositionSeverity.Error, code, message, branch?.Id, branch?.AnchorFloor, sourceFloor),
    ]);

    private sealed record Timeline(IReadOnlyList<FloorTimingCalculator.FloorData> Floors,
        double[] Times, double[] Bpms);

    private readonly record struct Tile(Point Position, double Rotation, double TrackAngle, bool Midspin,
        Appearance Appearance, string? Icon, Point Scale = default, double IconAngle = 0,
        bool IconFlipped = false, bool RedSwirl = false, double Opacity = 100, double IconBpm = 100);

    private readonly record struct Appearance(string ColorType, string Color, string SecondaryColor,
        double AnimDuration, string Style);

    private readonly record struct Point(double X, double Y)
    {
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y);
        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y);
        public static Point operator *(Point point, double scale) => new(point.X * scale, point.Y * scale);
    }
}
