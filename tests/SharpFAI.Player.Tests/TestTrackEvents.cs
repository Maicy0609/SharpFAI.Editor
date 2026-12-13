using Newtonsoft.Json.Linq;
using OpenTK.Mathematics;
using SharpFAI.Player.Engine;
using SharpFAI.Player.Engine.Events;
using SharpFAI.Framework;
using SharpFAI.Serialization;
using SharpFAI.Util;

namespace SharpFAI.Player.Tests;

public class TestTrackEvents
{
    [Test]
    public void LargeTrackStatePagesKeepAnIsolatedChangeAcrossPageBoundaries()
    {
        var table = new FloorTrackStateTable(250_001);
        FloorTrackState original = default;
        for (int i = 0; i < table.Count; i++)
            table.Initialize(i, original);

        var faded = original with { Opacity = .25f };
        table[127] = faded;
        table[128] = faded;
        table[table.Count - 1] = faded;
        Assert.That(table[126], Is.EqualTo(original));
        Assert.That(table[127], Is.EqualTo(faded));
        Assert.That(table[128], Is.EqualTo(faded));
        Assert.That(table[129], Is.EqualTo(original));
        Assert.That(table[table.Count - 2], Is.EqualTo(original));
        Assert.That(table[table.Count - 1], Is.EqualTo(faded));
        table[127] = original;
        table.CompactCompletedPage(127);
        Assert.That(table[127], Is.EqualTo(original));
        Assert.That(table[128], Is.EqualTo(faded));
    }

    [Test]
    public void PlaybackKeepsCoreTwirlSemanticsWithoutBindingEditorTwirlObjects()
    {
        Level chart = Chart(
            """{"floor":1,"eventType":"Twirl"}""",
            """{"floor":1,"eventType":"Twirl"}""",
            """{"floor":2,"eventType":"Twirl"}""",
            """{"floor":2,"eventType":"PositionTrack","positionOffset":[1,0],"justThisTile":true}""");

        var events = chart.DeserializeEvents();
        Assert.That(events[0], Is.TypeOf<SharpFAI.Events.Twirl>());
        Assert.That(events[2].Floor, Is.EqualTo(2));
        Assert.That(PlaybackEventBinder.BindForPlayback(chart).Single(), Is.InstanceOf<PositionTrack>());

        var timing = FloorTimingCalculator.Calculate(chart);
        Assert.That(timing[1].IsCCW, Is.False);
        Assert.That(timing[2].IsCCW, Is.True);

        var floors = chart.CreateFloors(default, usePositionTrack: false, calculateLegacyEntryTimes: false);
        Assert.That(floors[1].isCW, Is.False);
        Assert.That(floors[1].icon, Is.EqualTo(FloorIcon.Swirl));
        Assert.That(floors[1].events, Has.Count.EqualTo(2));
    }

    [Test]
    public void FloorIconsUseAuthoredOrderForPackedAndUnpackedTwirls()
    {
        Level chart = Chart(
            """{"floor":1,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":2}""",
            """{"floor":1,"eventType":"Twirl"}""",
            """{"floor":2,"eventType":"Twirl"}""",
            """{"floor":2,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":0.5}""",
            """{"floor":3,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":1.03}""",
            """{"floor":3,"eventType":"Twirl"}""",
            """{"floor":4,"eventType":"Twirl","active":false}""",
            """{"floor":4,"eventType":"Checkpoint"}""");

        FloorIcon[] expected = [FloorIcon.None, FloorIcon.Rabbit, FloorIcon.Swirl, FloorIcon.Swirl, FloorIcon.Checkpoint];
        Assert.That(chart.CreateFloors(default, false, false).Select(floor => floor.icon), Is.EqualTo(expected));
        for (int i = 0; i < chart.actions.Count; i++)
            if (TwirlEventToken.Pack(chart.actions[i]) is { } packed)
                chart.actions[i] = packed;
        Assert.That(chart.CreatePlaybackFloors(FloorCoreEvents.Read(chart)).Select(floor => floor.icon), Is.EqualTo(expected));
    }

    [Test]
    public void EffectiveSpeedCanWinOnTheTileAfterAMidTileChange()
    {
        Level chart = Chart(
            """{"floor":1,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":2,"angleOffset":90}""",
            """{"floor":2,"eventType":"Hold","duration":1}""",
            """{"floor":3,"eventType":"MultiPlanet","planets":"ThreePlanets"}""",
            """{"floor":3,"eventType":"Checkpoint"}""",
            """{"floor":4,"eventType":"Checkpoint"}""",
            """{"floor":4,"eventType":"MultiPlanet","planets":"ThreePlanets"}""");
        var core = FloorCoreEvents.Read(chart);
        var floors = chart.CreatePlaybackFloors(core);
        var timing = LevelRenderer.BuildTimeline(chart, floors, coreEvents: core);
        LevelUtils.ApplyPlaybackFloorIcons(floors, core, timing.FloorBpms,
            Array.ConvertAll(timing.PlanetTrack, static floor => floor.Count), 120);

        Assert.That(floors.Select(floor => floor.icon), Is.EqualTo(new[]
        {
            FloorIcon.None, FloorIcon.Rabbit, FloorIcon.Rabbit, FloorIcon.Checkpoint, FloorIcon.MultiPlanetThreeLess,
        }));
    }

    [Test]
    public void FirstCustomFloorIconOverridesAutomaticSelectionIncludingNone()
    {
        Level chart = Chart(
            """{"floor":1,"eventType":"Twirl"}""",
            """{"floor":1,"eventType":"SetFloorIcon","icon":"None"}""",
            """{"floor":1,"eventType":"SetFloorIcon","icon":"Rabbit"}""");
        var floors = chart.CreatePlaybackFloors(FloorCoreEvents.Read(chart));
        Assert.That(floors[1].icon, Is.EqualTo(FloorIcon.Swirl));
        Assert.That(FloorTrackStateResolver.Resolve(chart, floors)[1].Icon, Is.EqualTo(FloorIcon.None));
    }

    [Test]
    public void EditorPhasesAlsoApplyToCameraAndDecorationEvents()
    {
        Level level = Chart(
            """{"floor":0,"eventType":"Bookmark"}""",
            """{"floor":1,"eventType":"MoveCamera","duration":2,"active":"Disabled"}""",
            """{"floor":1,"eventType":"MoveTrack","scale":[null,50],"disabled":{"scale":true}}""");
        level.decorations!.Add(JObject.Parse("""{"floor":0,"eventType":"AddDecoration","image":"example.png"}"""));

        PlaybackEvent[] events = PlaybackEventBinder.Bind(level, includeDecorations: true);
        Assert.That(events[0], Is.InstanceOf<PreviewEvent>());
        Assert.That(events[0].Source, Is.InstanceOf<SharpFAI.Events.Bookmark>());
        Assert.That(events[1], Is.InstanceOf<RuntimeEvent>());
        Assert.That(events[1].Source, Is.InstanceOf<SharpFAI.Events.MoveCamera>());
        Assert.That(events[1].IsActive, Is.False);
        Assert.That(events[2], Is.InstanceOf<MoveTrack>());
        MoveTrack move = (MoveTrack)events[2];
        Assert.That(move.Scale?.X, Is.Null);
        Assert.That(move.Scale?.Y, Is.EqualTo(50f));
        Assert.That(move.Enabled("scale", move.Scale), Is.Null);
        Assert.That(events[3], Is.InstanceOf<PreviewEvent>());
        Assert.That(events[3].EventType, Is.EqualTo(EventType.AddDecoration));
    }

    [Test]
    public void PreviewEventsResolveLocallyAndDropEditorOnlyOffsetsInPlayback()
    {
        Level level = Chart(
            """{"floor":1,"eventType":"PositionTrack","positionOffset":[1,0],"editorOnly":true,"justThisTile":true}""",
            """{"floor":1,"eventType":"TileDimensions","width":150,"length":50}""",
            """{"floor":1,"eventType":"ColorTrack","trackStyle":"Gems","justThisTile":true}""",
            """{"floor":2,"eventType":"ChangeTrack","trackStyle":"Neon","trackDisappearAnimation":"Fade","beatsBehind":2}""",
            """{"floor":2,"eventType":"Hide","hideTileIcon":true}""",
            """{"floor":2,"eventType":"SetFloorIcon","icon":"Rabbit"}""",
            """{"floor":2,"eventType":"ColorTrack","active":false,"trackStyle":"Basic"}""",
            """{"floor":3,"eventType":"AnimateTrack","trackAnimation":"Grow","beatsAhead":1}""");
        Floor[] floors = Floors(5);
        FloorTrackState[] preview = FloorTrackStateResolver.Resolve(level, floors);
        FloorTrackState[] playback = FloorTrackStateResolver.Resolve(level, floors, includeEditorOnly: false);

        Assert.That(preview[1].Transform.Offset.X, Is.EqualTo(Floor.length * 2));
        Assert.That(playback[1].Transform.Offset, Is.EqualTo(Vector2.Zero));
        Assert.That(preview[2].Transform.Offset, Is.EqualTo(Vector2.Zero));
        Assert.That(preview[1].Style, Is.EqualTo(TrackStyleInfo.Gems));
        Assert.That(preview[2].Style, Is.EqualTo(TrackStyleInfo.Neon));
        Assert.That(preview[3].Dimensions, Is.EqualTo(new Vector2(1.5f, .5f)));
        Assert.That(preview[2].Icon, Is.EqualTo(FloorIcon.Rabbit));
        Assert.That(preview[3].HideIcon, Is.True);
        Assert.That(preview[3].Appear, Is.EqualTo(TrackAnimation.Grow));
        Assert.That(preview[3].Disappear, Is.EqualTo(TrackAnimation.Fade));
        Assert.That(preview[3].BeatsBehind, Is.EqualTo(2));
    }

    [Test]
    public void RuntimeEventsRespectOffsetsGapsAndRewind()
    {
        Level level = Chart(
            """{"floor":1,"eventType":"MoveTrack","startTile":[0,"Start"],"endTile":[-1,"End"],"gapLength":1,"angleOffset":180,"duration":2,"positionOffset":[1,0],"scale":[null,50],"rotationOffset":90,"opacity":20,"ease":"Linear"}""",
            """{"floor":1,"eventType":"RecolorTrack","startTile":[-1,"ThisTile"],"endTile":[-1,"ThisTile"],"duration":2,"trackColor":"ff0000","trackStyle":"Minimal","ease":"Linear"}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        timeline.Advance(.75);
        Assert.That(timeline.TransformAt(0, .75, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
        Assert.That(timeline.States[0].Style, Is.EqualTo(TrackStyleInfo.Minimal));
        Assert.That(timeline.ColorAt(0, .75), Is.EqualTo(new Vector4(1f, .75f, .75f, 1f)));
        timeline.Advance(1.5);
        (FloorRenderTransform moved, float opacity) = timeline.TransformAt(0, 1.5, false);
        Assert.That(moved.Offset.X, Is.EqualTo(Floor.length));
        Assert.That(moved.Scale, Is.EqualTo(new Vector2(1f, .75f)));
        Assert.That(moved.Rotation, Is.EqualTo(MathF.PI / 4f).Within(1e-6f));
        Assert.That(opacity, Is.EqualTo(.6f).Within(1e-6f));
        Assert.That(timeline.TransformAt(1, 1.5, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
        Assert.That(timeline.TransformAt(2, 1.5, false).Transform, Is.EqualTo(moved));

        timeline.Advance(0);
        Assert.That(timeline.States[0].Style, Is.EqualTo(TrackStyleInfo.Standard));
        Assert.That(timeline.ColorAt(0, 0), Is.EqualTo(Vector4.One));
        Assert.That(timeline.TransformAt(0, 0, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
        timeline.Advance(1.5);
        Assert.That(timeline.TransformAt(0, 1.5, false).Transform, Is.EqualTo(moved));
    }

    [Test]
    public void TrackSeekCheckpointsMatchSequentialReplayAcrossJumps()
    {
        const int floorCount = 640;
        string[] actions = Enumerable.Range(0, floorCount).SelectMany(floor => new[]
        {
            $$"""{"floor":{{floor}},"eventType":"MoveTrack","startTile":[0,"Start"],"endTile":[0,"ThisTile"],"positionOffset":[{{floor % 5}},0],"duration":4}""",
            $$"""{"floor":{{floor}},"eventType":"RecolorTrack","trackColor":"{{(floor % 2 == 0 ? "ff0000" : "0000ff")}}","duration":2}""",
        }).ToArray();
        Level level = Chart(actions);
        var expected = Runtime(level, floorCount);
        var actual = Runtime(level, floorCount);
        actual.PrepareSeekCheckpoints(CancellationToken.None);

        foreach (double time in new[] { 280.25, 64.75, 310.0, 309.9, 219.75, 0.25, 318.0 })
        {
            expected.Reset();
            expected.Advance(time);
            actual.Advance(time);
            Assert.That(actual.States, Is.EqualTo(expected.States), $"Track materials at {time}");
            foreach (int floor in new[] { 0, 128, 400, 600 })
            {
                Assert.That(actual.TransformAt(floor, time, false), Is.EqualTo(expected.TransformAt(floor, time, false)));
                Assert.That(actual.ColorAt(floor, time), Is.EqualTo(expected.ColorAt(floor, time)));
            }
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void MoveTrackUsesPlacedOriginAndOnlyAttachedPlanetsFollow(bool stick)
    {
        Level level = Chart(
            $$"""{"floor":1,"eventType":"PositionTrack","positionOffset":[2,3],"scale":150,"rotation":30,"stickToFloors":{{(stick ? "true" : "false")}},"justThisTile":true}""",
            """{"floor":1,"eventType":"MoveTrack","positionOffset":[-2,null],"scale":[null,50],"opacity":160,"rotationOffset":90,"angleOffset":-180,"duration":2}""",
            """{"floor":2,"eventType":"MoveTrack","startTile":[-1,"ThisTile"],"endTile":[-1,"ThisTile"],"positionOffset":[1,null],"angleOffset":-90,"duration":2}""");
        Floor[] floors = Floors(5);
        PlaybackEvent[] events = PlaybackEventBinder.Bind(level);
        FloorTrackState[] states = FloorTrackStateResolver.Resolve(level, floors, events, false);
        LevelRenderer.ApplyTrackPlacement(floors, states, states);
        RuntimeTrackTimeline timeline = new(events, floors, states, [0, .5, 1, 1.5, 2], 1);
        float spacing = Floor.length * 2f;

        timeline.Advance(.5);
        var (transform, opacity) = timeline.TransformAt(1, .5, false);
        Assert.That(floors[1].position.X, Is.EqualTo(3f * spacing));
        Assert.That(transform.Offset, Is.EqualTo(new Vector2(-spacing, 0)));
        Assert.That(transform.Scale, Is.EqualTo(new Vector2(1.5f, 1f)));
        Assert.That(transform.Rotation, Is.EqualTo(MathHelper.DegreesToRadians(60f)).Within(1e-6f));
        Assert.That(opacity, Is.EqualTo(1.3f).Within(1e-6f));
        Assert.That(timeline.PlanetMotionAt(1, .5), Is.EqualTo(stick ? (transform.Offset, transform.Rotation) : default));

        timeline.Advance(.75);
        Assert.That(timeline.TransformAt(1, .75, false).Transform.Offset.X, Is.EqualTo(-2f * spacing));
        timeline.Advance(1.75);
        var end = timeline.TransformAt(1, 1.75, false);
        Assert.That(end.Transform.Offset, Is.EqualTo(new Vector2(spacing, 0)));
        Assert.That(end.Transform.Scale, Is.EqualTo(new Vector2(1.5f, .5f)));
        Assert.That(end.Opacity, Is.EqualTo(1.6f));

        timeline.Advance(-.1);
        Assert.That(timeline.TransformAt(1, -.1, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
    }

    [Test]
    public void TrackAnimationsAndTaggedFloorRepeatsUsePlaybackClock()
    {
        Level level = Chart(
            """{"floor":0,"eventType":"AnimateTrack","trackAnimation":"Fade","beatsAhead":0,"trackDisappearAnimation":"Shrink","beatsBehind":0}""",
            """{"floor":1,"eventType":"MoveTrack","positionOffset":[1,0],"eventTag":"move"}""",
            """{"floor":1,"eventType":"RepeatEvents","tag":"move","repeatType":"Floor","floorCount":2,"gapLength":1,"executeOnCurrentFloor":true}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        timeline.Advance(.625);
        Assert.That(timeline.TransformAt(1, .625, false).Opacity, Is.EqualTo(.5f).Within(1e-6f));
        // Shrink uses OutQuad, so halfway through the tween only (1 - .5)^2 of the scale remains.
        Assert.That(timeline.TransformAt(0, .625, false).Transform.Scale.X, Is.EqualTo(.25f).Within(1e-6f));
        Assert.That(timeline.TransformAt(2, .625, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
        timeline.Advance(1.5);
        Assert.That(timeline.TransformAt(3, 1.5, false).Transform.Offset.X, Is.EqualTo(Floor.length * 2));
        Assert.That(timeline.TransformAt(4, 1.5, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
    }

    [TestCase(0)]
    [TestCase(40)]
    public void TrackFadeInRestoresOpacityBeforeLaterMoveTrack(int initialOpacity)
    {
        Level level = Chart(
            $$"""{"floor":2,"eventType":"PositionTrack","opacity":{{initialOpacity}},"justThisTile":true}""",
            """{"floor":2,"eventType":"AnimateTrack","trackAnimation":"Fade","beatsAhead":0,"justThisTile":true}""",
            """{"floor":3,"eventType":"MoveTrack","startTile":[-1,"ThisTile"],"endTile":[-1,"ThisTile"],"opacity":0,"duration":1}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        float OpacityAt(double time)
        {
            timeline.Advance(time);
            return timeline.TransformAt(2, time, false).Opacity;
        }

        Assert.That(OpacityAt(.9), Is.Zero);
        Assert.That(OpacityAt(1.125), Is.EqualTo(.5f));
        Assert.That(OpacityAt(1.3), Is.EqualTo(1f));
        Assert.That(OpacityAt(1.75), Is.EqualTo(.5f));
        Assert.That(OpacityAt(2), Is.Zero);
        Assert.That(OpacityAt(1.125), Is.EqualTo(.5f), "Seeking backwards restores the fade.");
    }

    [Test]
    public void MoveTrackOpacityCanRevealAFloorBeforeItsFadeIn()
    {
        Level level = Chart(
            """{"floor":2,"eventType":"AnimateTrack","trackAnimation":"Fade","beatsAhead":0,"justThisTile":true}""",
            """{"floor":2,"eventType":"MoveTrack","opacity":80,"duration":2,"angleOffset":-180}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        float OpacityAt(double time)
        {
            timeline.Advance(time);
            return timeline.TransformAt(2, time, false).Opacity;
        }

        Assert.That(OpacityAt(.25), Is.Zero);
        Assert.That(OpacityAt(.75), Is.EqualTo(.2f).Within(1e-6f));
        Assert.That(timeline.VisibilityAt(2).Intersects(new(.75, .75)), Is.True);
        Assert.That(OpacityAt(1), Is.EqualTo(.8f).Within(1e-6f));
        Assert.That(OpacityAt(1.125), Is.EqualTo(.9f).Within(1e-6f));
        Assert.That(OpacityAt(1.25), Is.EqualTo(1f));
        Assert.That(OpacityAt(.75), Is.EqualTo(.2f).Within(1e-6f));
    }

    [Test]
    public void AnimationWindowsUseChartStartAndKeepSignedExitDelay()
    {
        Level level = Chart(
            """{"floor":1,"eventType":"AnimateTrack","trackAnimation":"Fade","beatsAhead":2,"trackDisappearAnimation":"Fade","beatsBehind":-0.5,"justThisTile":true}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5, start: -.1);

        Assert.That(timeline.TransformAt(1, 0, false).Opacity, Is.EqualTo(.4f).Within(1e-6f));
        Assert.That(timeline.TransformAt(1, .775, false).Opacity, Is.EqualTo(.5f).Within(1e-6f));
        Assert.That(timeline.TransformAt(1, .9, false).Opacity, Is.Zero);
        Assert.That(timeline.TransformAt(2, .9, false).Opacity, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ExtendAndRetractFreezeMovingNeighborAtTriggerTime(bool extend)
    {
        // F2 extends from F1 and F1 retracts to F2 at t=1. The neighbor moves again at t=1.0625.
        int neighbor = extend ? 1 : 2;
        int floor = extend ? 2 : 1;
        Level level = Chart(
            extend ? """{"floor":2,"eventType":"AnimateTrack","trackAnimation":"Extend","beatsAhead":0,"justThisTile":true}"""
                : """{"floor":1,"eventType":"AnimateTrack","trackDisappearAnimation":"Retract","beatsBehind":0,"justThisTile":true}""",
            $$"""{"floor":0,"eventType":"MoveTrack","startTile":[{{neighbor}},"Start"],"endTile":[{{neighbor}},"Start"],"positionOffset":[null,20],"duration":4}""",
            $$"""{"floor":2,"eventType":"MoveTrack","startTile":[{{neighbor}},"Start"],"endTile":[{{neighbor}},"Start"],"angleOffset":22.5,"positionOffset":[null,0],"duration":0}""");
        var runtime = Runtime(level, 5);
        float sine = MathF.Sin(MathF.PI / 4);
        float weight = extend ? 1 - sine : sine;
        foreach (double time in new[] { 1.125, .75, 1.125 })
        {
            runtime.Advance(time);
            if (time < 1) continue;
            var pose = runtime.TransformAt(floor, time, false).Transform;
            Assert.That(pose.Offset.X, Is.EqualTo((neighbor - floor) * Floor.length * 2 * weight).Within(.001f));
            Assert.That(pose.Offset.Y, Is.EqualTo(10 * Floor.length * 2 * weight).Within(.001f));
            Assert.That(pose.Scale.X, Is.EqualTo(1 - weight).Within(1e-6f));
        }
    }

    [Test]
    public void MoveCanTakeOverSingleAxesMidRetract()
    {
        Level level = Chart(
            """{"floor":1,"eventType":"ChangeTrack","trackDisappearAnimation":"Retract","beatsBehind":0}""",
            """{"floor":1,"eventType":"MoveTrack","positionOffset":[0,2],"scale":[200,50],"duration":0}""",
            """{"floor":1,"eventType":"MoveTrack","angleOffset":225,"positionOffset":[0,null],"scale":[null,100],"duration":0.5}""");
        var runtime = Runtime(level, 5);
        runtime.Advance(1.25);
        var pose = runtime.TransformAt(1, 1.25, false);
        float sine = MathF.Sin(MathF.PI / 4);
        Assert.That(pose.Transform.Offset.X, Is.EqualTo(Floor.length * sine).Within(.001f));
        Assert.That(pose.Transform.Offset.Y, Is.Zero);
        Assert.That(pose.Transform.Scale.X, Is.Zero);
        Assert.That(pose.Transform.Scale.Y, Is.EqualTo(.5f + .25f * (1 - sine)).Within(1e-6f));
        Assert.That(pose.Opacity, Is.EqualTo(1));
    }

    [TestCase("Grow")]
    [TestCase("Grow_Spin")]
    public void GrowUsesOutQuadForScaleAndOutSineForSpin(string animation)
    {
        Level level = Chart(
            """{"floor":3,"eventType":"PositionTrack","scale":150,"opacity":40,"justThisTile":true}""",
            $$"""{"floor":3,"eventType":"AnimateTrack","trackAnimation":"{{animation}}","beatsAhead":1,"justThisTile":true}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        float rotation = animation == "Grow_Spin" ? -MathF.PI : 0f;
        var initial = timeline.TransformAt(3, .9, false);
        Assert.That(initial.Transform.Scale, Is.EqualTo(Vector2.Zero));
        Assert.That(initial.Transform.Rotation, Is.EqualTo(rotation).Within(1e-6f));
        var middle = timeline.TransformAt(3, 1.125, false);
        Assert.That(middle.Transform.Scale, Is.EqualTo(new Vector2(.75f)));
        Assert.That(middle.Transform.Rotation, Is.EqualTo(rotation * (1f - MathF.Sin(MathF.PI / 4))).Within(1e-6f));
        var end = timeline.TransformAt(3, 1.25, false);
        Assert.That(end.Transform.Scale, Is.EqualTo(Vector2.One));
        Assert.That(end.Transform.Rotation, Is.Zero);
        Assert.That(end.Opacity, Is.EqualTo(.4f));
    }

    [TestCase("Assemble", 400f)]
    [TestCase("Assemble_Far", 800f)]
    public void AssembleUsesWorldSpaceSpreadAndOutSineForBothTileShapes(string animation, float spread)
    {
        RuntimeTrackTimeline Create(string shape) => Runtime(Chart(new JObject
        {
            ["bpm"] = 120, ["version"] = 15, ["tileShape"] = shape,
            ["trackAnimation"] = animation, ["beatsAhead"] = 1,
        }), 16);

        RuntimeTrackTimeline timeline = Create("Long");
        var initial = timeline.TransformAt(14, 6.5, false).Transform;
        Assert.That(initial, Is.EqualTo(Create("Short").TransformAt(14, 6.5, false).Transform));
        Assert.That(MathF.Abs(initial.Offset.X), Is.InRange(spread * .5f, spread));
        Assert.That(MathF.Abs(initial.Offset.Y), Is.LessThanOrEqualTo(spread));
        Assert.That(MathF.Abs(initial.Rotation), Is.LessThanOrEqualTo(MathHelper.DegreesToRadians(75f)));
        float remaining = 1f - MathF.Sin(MathF.PI / 4);
        var middle = timeline.TransformAt(14, 6.625, false).Transform;
        Assert.That((middle.Offset - initial.Offset * remaining).Length, Is.LessThan(1e-4f));
        Assert.That(middle.Rotation, Is.EqualTo(initial.Rotation * remaining).Within(1e-6f));
        var end = timeline.TransformAt(14, 6.75, false).Transform;
        Assert.That(end, Is.EqualTo(new FloorRenderTransform(Vector2.Zero, Vector2.One, 0f)));
    }

    [TestCase("Drop", 800f)]
    [TestCase("Rise", -800f)]
    public void VerticalEntranceMovesLinearlyAndGrowsDuringFirstEighth(string animation, float height)
    {
        foreach (string shape in new[] { "Long", "Short" })
        {
            Level level = Chart(new JObject { ["bpm"] = 120, ["version"] = 15, ["tileShape"] = shape },
                $$"""{"floor":3,"eventType":"AnimateTrack","trackAnimation":"{{animation}}","beatsAhead":1,"justThisTile":true}""");
            RuntimeTrackTimeline timeline = Runtime(level, 5);

            // With one beat of lead, F3 moves from .5s to 1s and reaches full size at .5625s.
            var initial = timeline.TransformAt(3, .5, false).Transform;
            Assert.That(initial.Offset, Is.EqualTo(new Vector2(0f, height)));
            Assert.That(initial.Scale, Is.EqualTo(Vector2.Zero));
            Assert.That(timeline.TransformAt(3, .53125, false).Transform.Scale, Is.EqualTo(new Vector2(.75f)));
            Assert.That(timeline.TransformAt(3, .5625, false).Transform.Scale, Is.EqualTo(Vector2.One));
            Assert.That(timeline.TransformAt(3, .75, false).Transform.Offset.Y, Is.EqualTo(height * .5f));
            Assert.That(timeline.TransformAt(3, 1, false).Transform.Offset, Is.EqualTo(Vector2.Zero));
        }
    }

    [TestCase("Scatter")]
    [TestCase("Scatter_Far")]
    public void ScatterRotatesToAnAbsoluteAngleAndPreservesScaleAndOpacity(string animation)
    {
        Level level = Chart(
            """{"floor":1,"eventType":"PositionTrack","rotation":180,"scale":150,"opacity":40,"justThisTile":true}""",
            $$"""{"floor":1,"eventType":"AnimateTrack","trackDisappearAnimation":"{{animation}}","beatsBehind":0,"justThisTile":true}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        var middle = timeline.TransformAt(1, 1.125, false);
        var end = timeline.TransformAt(1, 1.25, false);
        float limit = MathHelper.DegreesToRadians(75f);
        Assert.That(end.Transform.Rotation, Is.InRange(-limit, limit));
        float halfSine = MathF.Sin(MathF.PI / 4);
        Assert.That(middle.Transform.Rotation,
            Is.EqualTo(MathF.PI + (end.Transform.Rotation - MathF.PI) * halfSine).Within(1e-5f));
        Assert.That(end.Transform.Scale, Is.EqualTo(new Vector2(1.5f)));
        Assert.That(end.Opacity, Is.EqualTo(.4f));
    }

    [TestCase("Fade")]
    [TestCase("Shrink")]
    [TestCase("Shrink_Spin")]
    [TestCase("Retract")]
    public void MoveTrackRestoresFloorsAfterLevelDisappearAnimation(string animation)
    {
        Level level = Chart(new JObject
        {
            ["bpm"] = 120, ["version"] = 15, ["trackDisappearAnimation"] = animation, ["beatsBehind"] = 0,
        },
            """{"floor":3,"eventType":"MoveTrack","startTile":[1,"Start"],"endTile":[1,"Start"],"positionOffset":[0,0],"scale":[100,100],"rotationOffset":0,"opacity":100,"duration":1,"ease":"Linear"}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5);

        timeline.Advance(1.125);
        var middle = timeline.TransformAt(1, 1.125, false);
        float halfSine = MathF.Sin(MathF.PI / 4);
        float scale = animation switch { "Fade" => 1f, "Retract" => 1f - halfSine, _ => .25f };
        Assert.That(middle.Transform.Scale.X, Is.EqualTo(scale).Within(1e-6f));
        Assert.That(middle.Opacity, Is.EqualTo(animation == "Fade" ? .5f : 1f));
        if (animation == "Retract")
            Assert.That(middle.Transform.Offset.X, Is.EqualTo(Floor.length * 2 * halfSine).Within(1e-4f));
        if (animation == "Shrink_Spin")
            Assert.That(middle.Transform.Rotation, Is.EqualTo(-MathF.PI * halfSine).Within(1e-6f));

        timeline.Advance(1.25);
        var end = timeline.TransformAt(1, 1.25, false);
        Assert.That(end.Opacity, Is.EqualTo(animation == "Fade" ? 0f : 1f));
        Assert.That(end.Transform.Scale, Is.EqualTo(animation == "Fade" ? Vector2.One : Vector2.Zero));

        timeline.Advance(1.75);
        var returning = timeline.TransformAt(1, 1.75, false);
        Assert.That(timeline.VisibilityAt(1).Intersects(new(1.75, 1.75)), Is.True);
        Assert.That(returning.Opacity * returning.Transform.Scale.X, Is.EqualTo(.5f).Within(1e-6f));
        Assert.That(returning.Transform.Offset, Is.EqualTo(end.Transform.Offset * .5f));
        Assert.That(returning.Transform.Rotation, Is.EqualTo(end.Transform.Rotation * .5f).Within(1e-6f));
        timeline.Advance(2);
        Assert.That(timeline.TransformAt(1, 2, false), Is.EqualTo((new FloorRenderTransform(Vector2.Zero, Vector2.One, 0f), 1f)));

        timeline.Advance(1.125);
        Assert.That(timeline.TransformAt(1, 1.125, false), Is.EqualTo(middle));
    }

    [TestCase("Scatter")]
    [TestCase("Scatter_Far")]
    public void OpeningMoveTrackCanBringScatteredFloorsBack(string animation)
    {
        Level level = Chart(
            $$"""{"floor":1,"eventType":"AnimateTrack","trackDisappearAnimation":"{{animation}}","beatsBehind":-100,"justThisTile":true}""",
            """{"floor":1,"eventType":"MoveTrack","opacity":0,"duration":0,"angleOffset":-900}""",
            """{"floor":1,"eventType":"MoveTrack","opacity":100,"positionOffset":[0,0],"rotationOffset":0,"duration":4,"angleOffset":-720}""",
            """{"floor":3,"eventType":"MoveTrack","startTile":[1,"Start"],"endTile":[1,"Start"],"opacity":0,"duration":0}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5, start: 3);

        timeline.Advance(.75);
        var scattered = timeline.TransformAt(1, .75, false);
        Assert.That(scattered.Opacity, Is.EqualTo(1));
        Assert.That(scattered.Transform.Offset, Is.Not.EqualTo(Vector2.Zero));

        timeline.Advance(2.5);
        var returning = timeline.TransformAt(1, 2.5, false);
        Assert.That(returning.Transform.Offset, Is.EqualTo(scattered.Transform.Offset * .5f));
        Assert.That(returning.Transform.Rotation, Is.EqualTo(scattered.Transform.Rotation * .5f));
        Assert.That(returning.Opacity, Is.EqualTo(.5f));

        timeline.Advance(3.6);
        var restored = timeline.TransformAt(1, 3.6, false);
        Assert.That(restored.Transform.Offset, Is.EqualTo(Vector2.Zero));
        Assert.That(restored.Transform.Rotation, Is.Zero);
        Assert.That(restored.Opacity, Is.EqualTo(1));
        Assert.That(timeline.VisibilityAt(1).Intersects(new(3.6, 3.6)), Is.True);
        Assert.That(timeline.TransformAt(1, 4.1, true).Opacity, Is.Zero);

        timeline.Advance(4.6);
        Assert.That(timeline.TransformAt(1, 4.6, false).Opacity, Is.Zero);
        timeline.Advance(2.5);
        Assert.That(timeline.TransformAt(1, 2.5, false), Is.EqualTo(returning));
    }

    [TestCase("Extend")]
    [TestCase("Fade")]
    public void OpeningFloorsAreVisibleDuringPositiveAudioLeadIn(string animation)
    {
        Level level = Chart($$"""{"floor":0,"eventType":"AnimateTrack","trackAnimation":"{{animation}}","beatsAhead":1}""");
        RuntimeTrackTimeline timeline = Runtime(level, 5, start: 3);

        float Visibility(int floor, double time)
        {
            (FloorRenderTransform transform, float opacity) = timeline.TransformAt(floor, time, false);
            return transform.Scale.X * opacity;
        }

        Assert.That(Visibility(0, 0), Is.EqualTo(1));
        Assert.That(Visibility(1, 0), Is.EqualTo(1));
        Assert.That(Visibility(2, 0), Is.Zero);
        Assert.That(Visibility(2, 3.625), Is.InRange(.1f, .9f));
        Assert.That(Visibility(2, 3.75), Is.EqualTo(1));
    }

    [Test]
    public void TrackAnimationUsesReferenceBpmForOffsetsAndLocalBpmForFadeDuration()
    {
        Level level = Chart(new JObject
        {
            ["bpm"] = 120, ["pitch"] = 100, ["version"] = 15,
            ["trackAnimation"] = "Fade", ["beatsAhead"] = 1,
        },
            """{"floor":1,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":480}""",
            """{"floor":2,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":960,"angleOffset":90}""",
            """{"floor":2,"eventType":"AnimateTrack","trackAnimation":"Fade","beatsAhead":1}""",
            """{"floor":3,"eventType":"AnimateTrack","trackAnimation":"None","beatsAhead":99,"disabled":{"trackAnimation":true},"trackDisappearAnimation":"Fade","beatsBehind":2}""");
        List<Floor> floors = level.CreateFloors();
        LevelRenderer.PlaybackTimeline playback = LevelRenderer.BuildTimeline(level, floors);
        PlaybackEvent[] events = PlaybackEventBinder.Bind(level);
        FloorTrackState[] states = FloorTrackStateResolver.Resolve(level, floors, events, false, playback.FloorBpms);
        RuntimeTrackTimeline timeline = new(events, floors, states,
            playback.EntryTimes, playback.Pitch, playback.FloorBpms);

        double firstFadeMidpoint = playback.EntryTimes[1] - 60.0 / 120 + 15.0 / 480;
        double laterFadeMidpoint = playback.EntryTimes[3] - 60.0 / 640 + 15.0 / 960;
        double exitFadeMidpoint = playback.EntryTimes[4] + 2 * 60.0 / 640 + 15.0 / 960;
        Assert.That(timeline.TransformAt(1, firstFadeMidpoint, false).Opacity, Is.EqualTo(.5f).Within(1e-6f));
        Assert.That(timeline.TransformAt(3, laterFadeMidpoint, false).Opacity, Is.EqualTo(.5f).Within(1e-6f));
        Assert.That(timeline.TransformAt(3, exitFadeMidpoint, false).Opacity, Is.EqualTo(.5f).Within(1e-6f));
    }

    [Test]
    public void RecolorMaterialsAreBakedOnceAndColorOnlyEventsShareGeometry()
    {
        Level level = Chart(
            """{"floor":1,"eventType":"RecolorTrack","startTile":[0,"Start"],"endTile":[0,"Start"],"trackStyle":"Gems"}""",
            """{"floor":2,"eventType":"RecolorTrack","startTile":[0,"Start"],"endTile":[1,"Start"],"trackColor":"ff2200"}""",
            """{"floor":3,"eventType":"RecolorTrack","startTile":[0,"Start"],"endTile":[0,"Start"],"trackStyle":"Minimal"}""");
        Floor[] floors = Floors(5);
        FloorTrackState[] preview = FloorTrackStateResolver.Resolve(level, floors);
        RuntimeTrackTimeline timeline = Runtime(level, 5);
        HashSet<FloorMaterial>?[] options = timeline.PrepareMaterials(CancellationToken.None);
        using FloorGeometry geometry = OfficialFloorMeshBaker.BakeLevel(floors, preview, 16, materialOptions: options);

        Assert.That(geometry.GetVariants(0).ToArray().Select(item => item.Material.Style), Is.EquivalentTo(
            new[] { TrackStyleInfo.Standard, TrackStyleInfo.Gems, TrackStyleInfo.Minimal }));
        Assert.That(geometry.GetVariants(1).Length, Is.EqualTo(1));

        timeline.Advance(.5);
        int revision = timeline.MaterialRevision;
        Assert.That(timeline.States[0].Style, Is.EqualTo(TrackStyleInfo.Gems));
        timeline.Advance(1);
        Assert.That(timeline.MaterialRevision, Is.EqualTo(revision));
        timeline.Advance(1.5);
        Assert.That(timeline.States[0].Style, Is.EqualTo(TrackStyleInfo.Minimal));
        timeline.Advance(0);
        Assert.That(timeline.States[0].Style, Is.EqualTo(TrackStyleInfo.Standard));
    }

    private static Level Chart(params string[] actions) =>
        Chart(new JObject { ["trackColor"] = "ffffff", ["bpm"] = 120, ["version"] = 15 }, actions);

    private static Level Chart(JObject settings, params string[] actions) => new(new Dictionary<string, object>
    {
        ["angleData"] = new JArray(0, 0, 0, 0),
        ["settings"] = settings,
        ["actions"] = new JArray(actions.Select(JObject.Parse)),
        ["decorations"] = new JArray(),
    });

    private static Floor[] Floors(int count) => Enumerable.Range(0, count)
        .Select(i => new Floor(0, 180, new System.Numerics.Vector2(i * Floor.length * 2, 0))
            { index = i, bpm = 120 }).ToArray();

    private static RuntimeTrackTimeline Runtime(Level level, int count, double start = 0)
    {
        Floor[] floors = Floors(count);
        PlaybackEvent[] events = PlaybackEventBinder.Bind(level);
        return new RuntimeTrackTimeline(events, floors, FloorTrackStateResolver.Resolve(level, floors, events, false),
            Enumerable.Range(0, count).Select(i => start + i * .5).ToArray(), 1);
    }
}
