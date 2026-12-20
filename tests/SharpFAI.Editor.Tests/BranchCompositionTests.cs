using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpenTK.Mathematics;
using SharpFAI.ChartComposition;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Framework;
using SharpFAI.Player.Engine;
using SharpFAI.Player.Engine.Events;
using SharpFAI.Player.Engine.Play;
using SharpFAI.Serialization;
using SharpFAI.Util;
using Thrust.Scene;

namespace SharpFAI.Editor.Tests;

[TestFixture]
public sealed class BranchCompositionTests
{
    [Test]
    public void ByTimeComposesBranchAtItsAnchorAndKeepsMainTimesStable()
    {
        JObject main = MainChart();
        BranchCompositionSource branch = Branch("branch-a", 1, [0, 0]);
        branch.Source["settings"]!["bpm"] = 240;

        BranchCompositionResult result = ChartComposer.Compose(main,
            [branch], new BranchCompositionOptions(KeepBpm: true));

        var angles = result.Chart["angleData"]!.Values<double>().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(angles, Does.Contain(999));
            Assert.That(result.Chart["decorations"], Is.TypeOf<JArray>());
            Assert.That(((JArray)result.Chart["decorations"]!).Count, Is.GreaterThan(0));
            Assert.That(result.Statistics.InsertedMidspins, Is.GreaterThan(0));
            Assert.That(result.Chart["sharpFaiAuthoring"], Is.Null);
            Assert.That(main["angleData"]!.Values<double>(), Is.EqualTo(new[] { 0d, 0d, 0d, 0d }));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void BranchCollisionsBecomeIndependentMidspinsOneMillisecondAfterTheMainHit(bool keepBpm)
    {
        BranchCompositionSource branch = Branch("branch-a", 1, [0, 0]);
        branch.Source["settings"]!["bpm"] = 240;
        BranchCompositionResult result = ChartComposer.Compose(MainChart(), [branch],
            new BranchCompositionOptions(KeepBpm: keepBpm));

        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var timing = FloorTimingCalculator.Calculate(level);
        int[] hits = result.Chart["decorations"]!.OfType<JObject>()
            .Where(item => item.Value<string>("tag")!.Contains("branch_1_")).Select(item => item.Value<int>("floor")).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result.Statistics.SharedCollisionAnchors, Is.Zero);
            Assert.That(result.Statistics.InsertedMidspins, Is.EqualTo(2));
            Assert.That(hits[0], Is.EqualTo(result.MainFloorMap[branch.AnchorFloor]));
            Assert.That(hits.Skip(1), Is.EqualTo(result.TimeAnchors.Values.Order()));
            Assert.That(hits.Skip(1).Select(floor => timing[floor].MidSpin), Is.All.True);
            Assert.That(hits.Select(floor => timing[floor].EntryTime), Is.EqualTo(new[] { .5, .75, 1.001 }).Within(.00002));
            Assert.That(result.MainFloorMap.Select(floor => timing[floor].EntryTime),
                Is.EqualTo(new[] { 0d, .5, 1, 1.5, 2 }).Within(.00002));
            Assert.That(result.BranchPlacements[branch.Id].FirstHitFloor, Is.EqualTo(hits[1]));
            Assert.That(result.Chart["actions"]!.OfType<JObject>().Any(item => item.Value<string>("eventType") == "PlaySound"), Is.False);
        });
    }

    [Test]
    public void FullyCoincidentBranchesStillGetPlayableMidspinsAndStartHidden()
    {
        JObject main = MainChart();
        var result = ChartComposer.Compose(main, [Branch("branch-a", 1, [0, 0])]);

        Assert.Multiple(() =>
        {
            Assert.That(result.Statistics.InsertedMidspins, Is.EqualTo(2));
            Assert.That(result.TimeAnchors.Keys.Order(), Is.EqualTo(new[] { 1.001, 1.501 }).Within(.00002));
            Assert.That(((JArray)result.Chart["actions"]!).OfType<JObject>().Any(item =>
                item.Value<string>("tag") == "sharpfai_branch_all" && item.Value<bool?>("visible") == false), Is.True);
        });
    }

    [Test]
    public void FirstHitAlignmentPlacesTheFirstBranchHitOnTheAnchor()
    {
        // A standalone chart at another BPM/offset/countdown, imported as a branch: its first hit
        // must land on the anchor instead of one opening sweep (666.7 ms at 90 BPM) after it.
        BranchCompositionSource branch = Branch("branch-a", 1, [0, 0]) with
        {
            StartMode = BranchStartMode.AnchorFirstHit,
        };
        branch.Source["settings"]!["bpm"] = 90;
        branch.Source["settings"]!["offset"] = 83;
        branch.Source["settings"]!["countdownTicks"] = 4;
        branch.Source["settings"]!["separateCountdownTime"] = true;

        BranchCompositionResult result = ChartComposer.Compose(MainChart(), [branch]);

        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var timing = FloorTimingCalculator.Calculate(level);
        Assert.Multiple(() =>
        {
            // The first hit coincides with the anchor and takes the 1 ms collision delay; the
            // second keeps its 666.7 ms spacing from the first.
            Assert.That(result.TimeAnchors.Keys.Order(), Is.EqualTo(new[] { .501, 1.166667 }).Within(.00002));
            Assert.That(timing[result.BranchPlacements[branch.Id].FirstHitFloor].EntryTime,
                Is.EqualTo(.501).Within(.00002));
            Assert.That(result.MainFloorMap.Select(floor => timing[floor].EntryTime),
                Is.EqualTo(new[] { 0d, .5, 1, 1.5, 2 }).Within(.00002));
        });
    }

    [Test]
    public void FirstHitAlignmentKeepsAnImportedChartOnTheSongGrid()
    {
        // Regression: main at 360 BPM/offset 166.333 and an imported branch at 90 BPM/offset 83
        // both land floor 1 at 83 ms standalone. Pivot alignment delayed the branch by 665.3 ms.
        JObject main = MainChart();
        main["settings"]!["bpm"] = 360;
        main["settings"]!["offset"] = 166.333;
        main["settings"]!["countdownTicks"] = 4;
        main["settings"]!["separateCountdownTime"] = true;
        main["angleData"] = new JArray(90, 90, 90, 90, 90, 90);
        BranchCompositionSource branch = Branch("piano", 1,
            [0, 999, 315, 999, 270, 999, 225, 999, 0, 999]) with
        {
            StartMode = BranchStartMode.AnchorFirstHit,
        };
        branch.Source["settings"]!["bpm"] = 90;
        branch.Source["settings"]!["offset"] = 83;
        branch.Source["settings"]!["countdownTicks"] = 4;
        branch.Source["settings"]!["separateCountdownTime"] = true;
        ((JArray)branch.Source["actions"]!).Add(new JObject
        {
            ["floor"] = 8, ["eventType"] = "Pause", ["duration"] = 2,
            ["countdownTicks"] = 0, ["angleCorrectionDir"] = "Backward",
        });

        BranchCompositionResult result = ChartComposer.Compose(main, [branch]);

        Assert.That(result.TimeAnchors.Keys.Order().Take(4),
            Is.EqualTo(new[] { .084, .250667, .417333, .584 }).Within(.00002),
            "Branch hits stay on the song grid, each taking only the 1 ms collision delay.");
    }

    [TestCase(BranchTimeMode.ByTime)]
    [TestCase(BranchTimeMode.ByFloor)]
    public void StartingPivotsDoNotAddInputsAndRemainingBranchHitsAreStillRequired(BranchTimeMode mode)
    {
        var branch = Branch("branch-a", 1, [0, 0]);
        branch.Source["settings"]!["bpm"] = 240;
        var result = ChartComposer.Compose(MainChart(), [branch], new(TimeMode: mode, HidePlayableTrack: false));
        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var floors = level.CreatePlaybackFloors(FloorCoreEvents.Read(level));
        var events = PlaybackEventBinder.BindForPlayback(level);
        var timing = LevelRenderer.BuildTimeline(level, floors, events);
        var track = new ManualTrack(floors, timing, events);
        // There is one main input at .5 s. The branch's pivot at .5 s needs no second press.
        // Following branch hits retain their original times in each composition mode.
        double[] inputs = mode == BranchTimeMode.ByTime
            ? [.5, .75, 1, 1.001, 1.5, 2] : [.5, 1, 1.5, 2];
        var session = new PlaySession();
        session.Start(track, 0, 0);
        foreach (double time in inputs)
        {
            session.Advance(time, session.Time, time, [new(time, true, 1)], 1);
            Assert.That(session.Failed, Is.False, $"A single press at {time} must suffice.");
        }
        Assert.That(session.Completed, Is.True);
        Assert.That(result.Statistics.InsertedMidspins, Is.EqualTo(mode == BranchTimeMode.ByTime ? 2 : 4));

        // Removing only the starting-pivot input must not turn the actual branch notes into auto tiles.
        if (mode == BranchTimeMode.ByTime)
        {
            session.Start(track, 0, 0);
            session.Advance(.5, 0, .5, [new(.5, true, 1)], 1);
            session.Advance(1.3, .5, 1.3, [], 1);
            Assert.That(session.Failed, Is.True, "The branch's floor one must still require a hit.");
        }
    }

    [TestCase(BranchTimeMode.ByTime)]
    [TestCase(BranchTimeMode.ByFloor)]
    public void BranchesContainingOnlyTheirStartingPivotRetainTheirVisualsWithoutAddingNotes(BranchTimeMode mode)
    {
        var branch = Branch("branch-a", 4, []);
        var result = ChartComposer.Compose(MainChart(), [branch], new(TimeMode: mode, AnimateBranchPlanets: true));
        Assert.Multiple(() =>
        {
            Assert.That(result.Chart["angleData"]!.Values<double>(), Is.EqualTo(new[] { 0d, 0d, 0d, 0d }));
            Assert.That(result.TimeAnchors, Is.Empty);
            Assert.That(result.Statistics.AddedGameplayInputs, Is.Zero);
            Assert.That(result.BranchPlacements[branch.Id].FirstHitFloor, Is.EqualTo(-1));
            Assert.That(result.BranchPlacements[branch.Id].EntryFloor, Is.EqualTo(4));
            Assert.That(result.Chart["decorations"]!.OfType<JObject>().Count(item =>
                item.Value<string>("tag")!.Contains("branch_1_0")), Is.EqualTo(1));
        });
    }

    [Test]
    public void AShortFirstStepIsNotReorderedByAnUnneededCollisionDelayOnThePivot()
    {
        var branch = Branch("branch-a", 1, [0]);
        branch.Source["settings"]!["bpm"] = 120000;
        var result = ChartComposer.Compose(MainChart(), [branch]);
        Assert.That(result.TimeAnchors.Keys.Single(), Is.EqualTo(.5005).Within(.00002));
    }

    [Test]
    public void CollisionDelayCannotReorderBranchHits()
    {
        var branch = Branch("branch-a", 1, [0, 0]);
        ((JArray)branch.Source["actions"]!).Add(new JObject
        {
            ["floor"] = 1, ["eventType"] = "SetSpeed", ["speedType"] = "Bpm", ["beatsPerMinute"] = 120000,
        });
        var error = Assert.Throws<CompositionException>(() => ChartComposer.Compose(MainChart(), [branch]));
        Assert.That(error!.Diagnostics.Single().Code, Is.EqualTo("branch.time.collision-order"));
    }

    [Test]
    public void LastMainHitCanBeFollowedByADelayedMidspinAndKeepsAuthoredSoundEvents()
    {
        JObject main = MainChart();
        ((JArray)main["actions"]!).Add(new JObject
        {
            ["floor"] = 4, ["eventType"] = "PlaySound", ["eventTag"] = "authored",
        });
        var result = ChartComposer.Compose(main, [Branch("branch-a", 3, [0])], new(KeepBpm: false));
        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var timing = FloorTimingCalculator.Calculate(level);
        int hit = result.TimeAnchors.Values.Single();
        Assert.That(timing[hit].MidSpin, Is.True);
        Assert.That(timing[hit].EntryTime - timing[result.MainFloorMap[4]].EntryTime, Is.EqualTo(.001).Within(.00002));
        var sound = result.Chart["actions"]!.OfType<JObject>().Single(item => item.Value<string>("eventType") == "PlaySound");
        Assert.That(sound.Value<string>("eventTag"), Is.EqualTo("authored"));
        Assert.That(sound.Value<int>("floor"), Is.EqualTo(result.MainFloorMap[4]));
    }

    [Test]
    public void ABranchMidspinDoesNotRestartTheAutomaticCameraFollow()
    {
        JObject main = MainChart();
        BranchCompositionSource branch = Branch("branch-a", 1, [0, 0]);
        branch.Source["settings"]!["bpm"] = 240;
        BranchCompositionResult result = ChartComposer.Compose(main, [branch]);
        var (originalFloors, originalTimeline, _) = Read(main);
        var (mergedFloors, mergedTimeline, events) = Read(result.Chart);
        var settings = new LevelPlaybackSettings { CameraRelativeTo = EventEnums.CamMovementType.Player };
        float spacing = Floor.length * 2;
        var expected = new CameraFollowTimeline(originalFloors, originalTimeline, settings, spacing);
        var actual = LevelRenderer.BuildCameraTimeline(events, mergedFloors, mergedTimeline, settings, spacing);
        double split = result.TimeAnchors.Keys.Order().ElementAt(1);
        Assert.That(actual, Is.Not.Null);
        foreach (double time in new[] { split - .01, split, split + .1, split + .4 })
            Assert.That((actual!.Evaluate(time, 100).Position - expected.Follow(time, null)).Length, Is.LessThan(.01f));

        static (List<Floor>, LevelRenderer.PlaybackTimeline, PlaybackEvent[]) Read(JObject root)
        {
            var level = new Level(root.ToObject<Dictionary<string, object>>()!);
            var core = FloorCoreEvents.Read(level);
            var floors = level.CreatePlaybackFloors(core);
            var events = PlaybackEventBinder.BindForEditor(level);
            return (floors, LevelRenderer.BuildTimeline(level, floors, events, core), events);
        }
    }

    [Test]
    public void MainTrackCopiesRespectTheSameRadiusChangesAsThePlanets()
    {
        JObject main = MainChart();
        ((JArray)main["actions"]!).Add(new JObject
        {
            ["floor"] = 1, ["eventType"] = "ScaleRadius", ["scale"] = 150,
        });
        JObject composed = ChartComposer.Compose(main, [Branch("branch-a", 1, [0])]).Chart;
        var copies = ((JArray)composed["decorations"]!).OfType<JObject>()
            .Where(item => item.Value<string>("tag") == "sharpfai_main_track_copy").ToArray();
        Assert.That(copies.Select(item => item["position"]![0]!.Value<double>()),
            Is.EqualTo(new[] { 0d, 1.5, 3d, 4.5, 6d }));
    }

    [Test]
    public void ComposedTracksRetainAuthoredSpeedIconsAtTheirOriginalTiles()
    {
        JObject main = MainChart();
        var branch = Branch("branch-a", 1, [0, 0]) with { RelativeTo = "Tile" };
        ((JArray)main["actions"]!).Add(Speed(2, 90));
        ((JArray)branch.Source["actions"]!).Add(Speed(0, 180));
        ((JArray)branch.Source["actions"]!).Add(Speed(1, 420));
        ((JArray)branch.Source["actions"]!).Add(Speed(2, 120));
        var result = ChartComposer.Compose(main, [branch]);
        var objects = result.Chart["decorations"]!.OfType<JObject>().ToArray();
        var mainCopies = objects.Where(item => item.Value<string>("tag") == "sharpfai_main_track_copy")
            .OrderBy(item => item.Value<int>("floor")).ToArray();
        var branchCopies = objects.Where(item => item.Value<string>("tag")!.Contains("branch_1_")).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(mainCopies.Select(item => item.Value<string>("trackIcon")),
                Is.EqualTo(new[] { "None", "None", "Snail", "None", "None" }));
            Assert.That(mainCopies[2].Value<int>("floor"), Is.EqualTo(result.MainFloorMap[2]));
            Assert.That(mainCopies[2].Value<double>("trackSetSpeedIconBpm"), Is.EqualTo(90));
            Assert.That(branchCopies.Select(item => item.Value<string>("trackIcon")),
                Is.EqualTo(new[] { "Rabbit", "DoubleRabbit", "DoubleSnail" }));
            Assert.That(branchCopies.Select(item => item.Value<double>("trackSetSpeedIconBpm")),
                Is.EqualTo(new[] { 180d, 420d, 120d }));
            Assert.That(branchCopies.Select(item => item.Value<int>("floor")), Is.All.EqualTo(result.MainFloorMap[1]));
            Assert.That(branchCopies.Select(item => item.Value<int>("depth")), Is.EqualTo(new[] { 50, 51, 52 }));
        });

        static JObject Speed(int floor, double bpm) => new()
        {
            ["floor"] = floor, ["eventType"] = "SetSpeed", ["speedType"] = "Bpm", ["beatsPerMinute"] = bpm,
        };
    }

    [Test]
    public void ComposedSpeedIconsCompensateForTheFloorMeshHeading()
    {
        JObject main = MainChart();
        main["angleData"] = new JArray(90, 90, 90, 90);
        var branch = Branch("branch-a", 1, [45, 45]) with { Rotation = 25 };
        ((JArray)main["actions"]!).Add(Speed(1, 180));
        ((JArray)branch.Source["actions"]!).Add(Speed(1, 90));
        var result = ChartComposer.Compose(main, [branch], new BranchCompositionOptions(BranchTimeMode.ByFloor));
        var objects = result.Chart["decorations"]!.OfType<JObject>().ToArray();
        JObject mainCopy = objects.Single(item => item.Value<string>("tag") == "sharpfai_main_track_copy" &&
            item.Value<int>("floor") == result.MainFloorMap[1]);
        JObject branchCopy = objects.Single(item => item.Value<string>("tag") == "sharpfai_branch_1_1");

        Assert.Multiple(() =>
        {
            Assert.That(mainCopy.Value<string>("trackIcon"), Is.EqualTo("Rabbit"));
            Assert.That(Facing(mainCopy), Is.EqualTo(0));
            Assert.That(branchCopy.Value<string>("trackIcon"), Is.EqualTo("Snail"));
            Assert.That(Facing(branchCopy), Is.EqualTo(25));
        });

        static double Facing(JObject item) => (item.Value<double>("rotation") + item.Value<double>("trackIconAngle")) % 360;

        static JObject Speed(int floor, double bpm) => new()
        {
            ["floor"] = floor, ["eventType"] = "SetSpeed", ["speedType"] = "Bpm", ["beatsPerMinute"] = bpm,
        };
    }

    [Test]
    public void BranchPresentationAppliesPositionScaleAndOpacityToComposedObjects()
    {
        BranchCompositionSource branch = Branch("branch-a", 1, [0, 0]) with
        {
            PositionX = 2,
            PositionY = -1,
            Scale = 50,
            Opacity = 40,
            Merge = new BranchMergeSettings(Opacity: 80),
        };

        BranchCompositionResult composed = ChartComposer.Compose(MainChart(), [branch]);
        JObject[] objects = ((JArray)composed.Chart["decorations"]!).OfType<JObject>()
            .Where(item => item.Value<string>("tag")?.Contains("branch_1_", StringComparison.Ordinal) == true)
            .OrderBy(item => item.Value<string>("tag"))
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(composed.BranchPlacements[branch.Id], Is.EqualTo(new BranchPlacement(composed.MainFloorMap[1], 1, 0)
                { FirstHitFloor = composed.TimeAnchors.Values.Min() }));
            Assert.That(objects, Has.Length.EqualTo(3));
            Assert.That(objects[0]["position"]!.Values<double>(), Is.EqualTo(new[] { 3d, -1d }));
            Assert.That(objects[1]["position"]!.Values<double>(), Is.EqualTo(new[] { 3.5d, -1d }));
            Assert.That(objects[2]["position"]!.Values<double>(), Is.EqualTo(new[] { 4d, -1d }));
            Assert.That(objects[0]["scale"]!.Values<double>(), Is.EqualTo(new[] { 50d, 50d }));
            Assert.That(objects[0].Value<double>("trackOpacity"), Is.EqualTo(32).Within(.0001));
        });
    }

    [Test]
    public void ByFloorConsumesTwoMidspinSlotsPerBranchHitAndKeepsItsStartingPivot()
    {
        JObject main = MainChart();
        BranchCompositionSource branch = Branch("branch-a", 1, [180, 0]);

        BranchCompositionResult result = ChartComposer.Compose(main,
            [branch], new BranchCompositionOptions(BranchTimeMode.ByFloor, HidePlayableTrack: false));

        var angles = result.Chart["angleData"]!.Values<double>().ToArray();
        Assert.That(angles.Count(angle => angle == 999), Is.EqualTo(4));
        Assert.That(result.Statistics.BranchFloorCount, Is.EqualTo(3));
        Assert.That(result.Chart["actions"]!.OfType<JObject>().Any(item => item.Value<string>("eventType") == "PlaySound"), Is.False);
    }

    [Test]
    public void ByFloorUsesEachBranchsActualSlotAsThePreviewAnchor()
    {
        BranchCompositionSource first = Branch("first", 1, [0]);
        BranchCompositionSource second = Branch("second", 2, [0]) with { PositionX = 2, Rotation = 90 };
        BranchCompositionResult result = ChartComposer.Compose(MainChart(), [first, second],
            new BranchCompositionOptions(BranchTimeMode.ByFloor));
        JObject[] tiles = result.Chart["decorations"]!.OfType<JObject>()
            .Where(item => item.Value<string>("tag")?.Contains("branch_2_", StringComparison.Ordinal) == true).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.BranchPlacements[second.Id], Is.EqualTo(new BranchPlacement(result.MainFloorMap[3], 3, 0)
                { FirstHitFloor = result.MainFloorMap[4] - 2 }));
            Assert.That(tiles[0].Value<int>("floor"), Is.EqualTo(result.MainFloorMap[3]));
            Assert.That(tiles[0]["position"]!.Values<double>(), Is.EqualTo(new[] { 5d, 0d }));
            Assert.That(tiles[1]["position"]!.Values<double>(), Is.EqualTo(new[] { 5d, 1d }));
        });
    }

    [TestCase(BranchTimeMode.ByTime, 120)]
    [TestCase(BranchTimeMode.ByTime, 240)]
    [TestCase(BranchTimeMode.ByFloor, 120)]
    public void ExportedBranchTileRemainsVisibleUntilThePlanetsLeave(BranchTimeMode mode, int bpm)
    {
        JObject main = MainChart();
        var document = EditorDocument.FromRoot(null, main);
        BranchTrack branch = BranchTrack.Create("branch-a", "Branch", 1, main) with
        {
            Source = Branch("branch-a", 1, [0]).Source,
            Presentation = new BranchPresentation(2, -1, RelativeTo: "Tile"),
            Merge = new BranchMergeSettings(TimeMode: mode),
        };
        branch.Source["settings"]!["bpm"] = bpm;
        document.AddBranch(branch);
        BranchCompositionResult result = document.ComposeBranches([branch]);
        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var floors = level.CreatePlaybackFloors(FloorCoreEvents.Read(level));
        var events = PlaybackEventBinder.BindForPlayback(level);
        var timing = LevelRenderer.BuildTimeline(level, floors, events);
        var decorations = ImageDecorationTimeline.Build(events, floors, timing.EntryTimes, timing.FloorBpms,
            null, [], CancellationToken.None)!;
        var branchTiles = decorations.Items.Where(item => item.Tags.Any(tag => tag.Contains("branch_1_"))).ToArray();
        string planetTag = result.BranchPlacements[branch.Id].PlanetTag!;
        var planets = decorations.Items.Where(item => item.Tags.Contains(planetTag)).ToArray();
        double first = timing.EntryTimes[result.BranchPlacements[branch.Id].EntryFloor];
        int secondHit = mode == BranchTimeMode.ByTime ? result.TimeAnchors.Values.Max() : result.MainFloorMap[2] - 2;
        double second = timing.EntryTimes[secondHit];
        double middle = (first + second) / 2;
        double exit = second + 60d / bpm;
        var camera = new Camera2D { ViewportWidth = 1440, ViewportHeight = 800, Zoom = .8f };
        Vector2 Center(ImageDecorationTimeline.Item item, double time) => ImageDecorationRenderer.ModelFor(
            Vector2.One, item, item.At(time), camera, 150, .8f,
            static (_, _) => (new Vector2(300, 50), Vector2.One, 0), static _ => Vector2.Zero).Row3.Xy;
        Vector2 anchor = Center(branchTiles[0], middle);

        Assert.Multiple(() =>
        {
            Assert.That(branchTiles, Has.Length.EqualTo(2));
            Assert.That(branchTiles.Select(item => item.Floor), Is.All.EqualTo(result.MainFloorMap[1]));
            Assert.That(branchTiles.Select(item => item.Initial.RelativeTo), Is.All.EqualTo("Tile"));
            Assert.That(branchTiles.Select(item => item.Initial.Position.X), Is.EqualTo(new[] { 2f, 3f }));
            Assert.That(branchTiles[0].At(first - .001).Visible, Is.True);
            Assert.That(planets, Has.Length.EqualTo(2));
            Assert.That(planets.All(item => !item.At(first - .011).Visible), Is.True);
            Assert.That(planets.All(item => item.At(first - .001).Visible), Is.True);
            Assert.That((Center(planets[0], middle) - anchor).Length, Is.LessThan(.001f));
            Assert.That((Center(planets[1], middle) - anchor - new Vector2(0, 150)).Length, Is.LessThan(.001f));
            Assert.That((Center(planets[1], second) - Center(branchTiles[1], second)).Length, Is.LessThan(.001f));
            Assert.That(planets.All(item => !item.At(exit + .001).Visible), Is.True);
            Assert.That(branchTiles[0].At(first).Visible, Is.True);
            Assert.That(branchTiles[0].At(second - .001).Visible, Is.True);
            Assert.That(branchTiles[0].At(second).Visible, Is.False);
            Assert.That(branchTiles[1].At(second).Visible, Is.True);
            Assert.That(branchTiles[1].At(exit + .001).Visible, Is.False);
            Assert.That(branchTiles[0].At(first - .001).Visible, Is.True);
        });
    }

    [TestCase(null)]
    [TestCase("Global")]
    [TestCase("Tile")]
    [TestCase("RedPlanet")]
    [TestCase("BluePlanet")]
    [TestCase("GreenPlanet")]
    public void WorldRelativeBranchPlanetsLandOnScaledRotatedTilesWithoutCameraParallax(string? relativeTo)
    {
        JObject main = MainChart();
        main["settings"]!["tileShape"] = "Short";
        var branch = Branch("branch-a", 1, [0, 90, 45]) with
        {
            RelativeTo = relativeTo, Scale = 42, Rotation = 32, PositionX = 2, PositionY = -3,
        };
        branch.Source["settings"]!["bpm"] = 240;
        var result = ChartComposer.Compose(main, [branch], new BranchCompositionOptions(CameraFollow: true));
        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var floors = level.CreatePlaybackFloors(FloorCoreEvents.Read(level));
        var events = PlaybackEventBinder.BindForPlayback(level);
        var timing = LevelRenderer.BuildTimeline(level, floors, events);
        const float tileSpacing = 100;
        var decorations = ImageDecorationTimeline.Build(events, floors, timing.EntryTimes, timing.FloorBpms,
            null, [], CancellationToken.None, tileSize: tileSpacing)!;
        var tiles = decorations.Items.Where(item => item.Tags.Any(tag => tag.StartsWith("sharpfai_branch_1_"))).ToArray();
        string group = result.BranchPlacements[branch.Id].PlanetTag!;
        var planets = decorations.Items.Where(item => item.Tags.Contains(group)).ToArray();
        var camera = new Camera2D { ViewportWidth = 1440, ViewportHeight = 800, Zoom = .8f, Rotation = 12 };
        int[] hitFloors = [result.BranchPlacements[branch.Id].EntryFloor, .. result.TimeAnchors.Values.Order()];
        Assert.That(hitFloors, Has.Length.EqualTo(tiles.Length));
        for (int i = 0; i < hitFloors.Length; i++)
        {
            double time = timing.EntryTimes[hitFloors[i]];
            camera.Position = new Vector2(80 + i * 40, -120 + i * 30);
            Vector2 center = Center(tiles[i], time);
            var landed = planets[i % 2];
            Assert.That((Center(landed, time) - center).Length, Is.LessThan(.001f), $"Branch floor {i}");
            Assert.That(landed.At(time).Parallax, Is.EqualTo(Vector2.Zero));
            Assert.That(landed.At(time).RelativeTo, Is.EqualTo(relativeTo ?? "Global"));
        }

        Vector2 Center(ImageDecorationTimeline.Item item, double time) => ImageDecorationRenderer.ModelFor(
            Vector2.One, item, item.At(time), camera, tileSpacing, .8f,
            static (floor, _) => (new Vector2(floor * 180, 30), Vector2.One, 0),
            _ => new Vector2(51, (float)(time * 80))).Row3.Xy;
    }

    [TestCase("Global", 3d, false)]
    [TestCase("RedPlanet", 3d, false)]
    [TestCase("BluePlanet", 3d, false)]
    [TestCase("GreenPlanet", 3d, false)]
    [TestCase("Camera", .5d, true)]
    [TestCase("CameraAspect", .5d, true)]
    public void BranchPlacementUsesDecorationCoordinates(string relativeTo, double nextX, bool lockScale)
    {
        var branch = Branch("branch-a", 1, [0]) with { RelativeTo = relativeTo, PositionX = 2 };
        JObject[] tiles = ChartComposer.Compose(MainChart(), [branch]).Chart["decorations"]!.OfType<JObject>()
            .Where(item => item.Value<string>("tag")?.Contains("branch_1_") == true).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(tiles.Select(item => item.Value<string>("relativeTo")), Is.All.EqualTo(relativeTo));
            Assert.That(tiles.Select(item => item["position"]![0]!.Value<double>()), Is.EqualTo(new[] { 2d, nextX }));
            Assert.That(tiles.Select(item => item.Value<bool>("lockScale")), Is.All.EqualTo(lockScale));
        });
    }

    [TestCase("Camera", "Long", 150f)]
    [TestCase("CameraAspect", "Short", 100f)]
    public void CameraRelativeBranchKeepsScaledTilesConnectedWhileScrolling(string relativeTo, string shape, float tileSpacing)
    {
        JObject main = MainChart();
        main["settings"]!["tileShape"] = shape;
        var branch = Branch("branch-a", 1, [0]) with { RelativeTo = relativeTo, Scale = 50, Rotation = 25, PositionX = 2 };
        branch.Source["settings"]!["countdownTicks"] = 4;
        ((JArray)branch.Source["actions"]!).Add(new JObject
            { ["floor"] = 1, ["eventType"] = "ScaleRadius", ["scale"] = 150 });
        var result = ChartComposer.Compose(main, [branch], new BranchCompositionOptions(CameraFollow: true));
        var level = new Level(result.Chart.ToObject<Dictionary<string, object>>()!);
        var floors = level.CreatePlaybackFloors(FloorCoreEvents.Read(level));
        var events = PlaybackEventBinder.BindForPlayback(level);
        var timing = LevelRenderer.BuildTimeline(level, floors, events);
        var decorations = ImageDecorationTimeline.Build(events, floors, timing.EntryTimes, timing.FloorBpms,
            null, [], CancellationToken.None, tileSize: tileSpacing)!;
        var tiles = decorations.Items.Where(item => item.Tags.Any(tag => tag.Contains("branch_1_"))).ToArray();
        string group = result.BranchPlacements[branch.Id].PlanetTag!;
        var planets = decorations.Items.Where(item => item.Tags.Contains(group)).ToArray();
        var camera = new Camera2D { ViewportWidth = 1440, ViewportHeight = 800, Zoom = .8f, Rotation = 12 };
        double first = timing.EntryTimes[result.BranchPlacements[branch.Id].EntryFloor], second = timing.EntryTimes[result.TimeAnchors.Values.Max()];
        double middle = (first + second) / 2;

        Vector2 Center(ImageDecorationTimeline.Item item, double time)
        {
            var model = ImageDecorationRenderer.ModelFor(Vector2.One, item, item.At(time), camera, tileSpacing, .8f,
                static (_, _) => (Vector2.Zero, Vector2.One, 0), static _ => Vector2.Zero);
            return model.Row3.Xy * new Vector2(camera.WorldViewWidth, camera.WorldViewHeight) * .5f;
        }

        Assert.Multiple(() =>
        {
            Assert.That((Center(tiles[1], first) - Center(tiles[0], first)).Length,
                Is.EqualTo(tileSpacing * .5f).Within(.001));
            Assert.That((Center(tiles[1], middle) - Center(tiles[0], middle)).Length,
                Is.EqualTo(tileSpacing * .5f).Within(.001));
            Assert.That((Center(tiles[0], middle) - Center(tiles[0], first)).Length,
                Is.EqualTo(tileSpacing * .25f).Within(.001));
            Assert.That((Center(planets[0], middle) - Center(tiles[0], middle)).Length, Is.LessThan(.001f));
            Assert.That((Center(planets[1], second) - Center(tiles[1], second)).Length, Is.LessThan(.001f));
        });
    }

    [Test]
    public void InvalidAnchorReturnsStructuredDiagnostics()
    {
        var error = Assert.Throws<CompositionException>(() => ChartComposer.Compose(MainChart(),
            [Branch("branch-a", 0, [180])]));

        Assert.That(error!.Diagnostics.Single().Code, Is.EqualTo("branch.anchor.invalid"));
    }

    [Test]
    public void CompactTwirlTokensRemainValidAfterRemapping()
    {
        JObject main = MainChart();
        ((JArray)main["actions"]!).Add(TwirlEventToken.Create(2));

        BranchCompositionSource branch = Branch("branch-a", 1, [0]);
        branch.Source["settings"]!["bpm"] = 240;
        BranchCompositionResult result = ChartComposer.Compose(main, [branch]);

        JToken twirl = ((JArray)result.Chart["actions"]!).Single(item =>
            TwirlEventToken.TryGetFloor(item, out _));
        Assert.Multiple(() =>
        {
            Assert.That(twirl, Is.TypeOf<JRaw>());
            Assert.That(TwirlEventToken.TryGetFloor(twirl, out int floor), Is.True);
            Assert.That(floor, Is.GreaterThan(2));
        });
    }

    [Test]
    public void ModEventAnchorsUseTheSameInsertionMapAsChartEvents()
    {
        JObject main = MainChart();
        main["sharpFaiMods"] = new JObject
        {
            ["formatVersion"] = 1,
            ["events"] = new JArray(new JObject
            {
                ["id"] = "mod-event",
                ["type"] = "example.effect",
                ["schemaVersion"] = 1,
                ["anchor"] = new JObject { ["floor"] = 2, ["angleOffsetDegrees"] = 0 },
                ["payload"] = new JObject(),
            }),
        };

        BranchCompositionSource branch = Branch("branch-a", 1, [0]);
        branch.Source["settings"]!["bpm"] = 240;
        BranchCompositionResult result = ChartComposer.Compose(main, [branch]);

        int floor = result.Chart["sharpFaiMods"]!["events"]![0]!["anchor"]!.Value<int>("floor");
        Assert.That(floor, Is.GreaterThan(2));
    }

    internal static JObject MainChart() => new()
    {
        ["settings"] = new JObject
        {
            ["bpm"] = 120,
            ["offset"] = 0,
            ["countdownTicks"] = 0,
            ["separateCountdownTime"] = false,
            ["version"] = 19,
            ["trackColor"] = "debb7b",
        },
        ["angleData"] = new JArray(0, 0, 0, 0),
        ["actions"] = new JArray(),
        ["decorations"] = new JArray(),
    };

    internal static BranchCompositionSource Branch(string id, int anchor, IEnumerable<double> angles) =>
        new(id, id, anchor, true, new JObject
        {
            ["settings"] = new JObject
            {
                ["bpm"] = 120,
                ["offset"] = 0,
                ["countdownTicks"] = 0,
                ["separateCountdownTime"] = false,
                ["version"] = 19,
                ["trackColor"] = "63a9ff",
            },
            ["angleData"] = new JArray(angles),
            ["actions"] = new JArray(),
            ["decorations"] = new JArray(),
        }, new());
}
