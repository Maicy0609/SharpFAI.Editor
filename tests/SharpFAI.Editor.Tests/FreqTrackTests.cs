using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.FreqTrack;

namespace SharpFAI.Editor.Tests;

public sealed class FreqTrackTests
{
    [Test]
    public void ToneTableMatchesEqualTemperamentFromC0ThroughB8()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FrequencyTone.All, Has.Count.EqualTo(108));
            Assert.That(FrequencyTone.All[0].Name, Is.EqualTo("C0"));
            Assert.That(FrequencyTone.All[0].Hertz, Is.EqualTo(16.3516).Within(.001));
            Assert.That(FrequencyTone.All[48].Name, Is.EqualTo("C4"));
            Assert.That(FrequencyTone.All[48].Hertz, Is.EqualTo(261.6256).Within(.001));
            Assert.That(FrequencyTone.All[57].Name, Is.EqualTo("A4"));
            Assert.That(FrequencyTone.All[57].Hertz, Is.EqualTo(440).Within(.001));
            Assert.That(FrequencyTone.All[^1].Name, Is.EqualTo("B8"));
        });
    }

    [Test]
    public void FixedAndNoiseSegmentsMatchPluginAngleRules()
    {
        var fixedAngles = FreqTrackLogic.AddSegmentsAsFloor(90, 4, 15);
        Assert.That(fixedAngles, Is.EqualTo(new[] { 105d, 195d, 285d }));

        var noiseAngles = FreqTrackLogic.GenerateNoiseSegment(90, 6, 15, new Random(1234));
        Assert.That(noiseAngles, Has.Count.EqualTo(5));
        for (int i = 0; i < noiseAngles.Count; i++)
        {
            double previous = i == 0 ? 15 : noiseAngles[i - 1];
            double delta = (noiseAngles[i] - previous + 360) % 360;
            Assert.That(delta, Is.InRange(65, 115));
        }
    }

    [Test]
    public void FrequencyInsertionIsOneUndoableEditAndMovesLaterEvents()
    {
        var document = new EditorDocument();
        document.InsertTiles(0, [0, 90, 90]);
        JObject oldSpeed = JObject.Parse(
            """{"floor":1,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":180,"bpmMultiplier":1,"angleOffset":0}""");
        JObject bookmark = JObject.Parse("""{"floor":2,"eventType":"Bookmark"}""");
        document.Add(oldSpeed, decoration: false);
        document.Add(bookmark, decoration: false);
        int anglesBefore = document.LastFloor;
        int eventsBefore = document.SnapshotForPlayback().actions.Count;
        int changeBefore = document.ChangeVersion;

        bool applied = document.InsertFrequencyTrack(1, [45, 135], 240, 300);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(document.LastFloor, Is.EqualTo(anglesBefore + 2));
            Assert.That(document.ChangeVersion, Is.EqualTo(changeBefore + 1));
            Assert.That(document.Events(1).Count(item => EditorDocument.Type(item) == "SetSpeed"),
                Is.EqualTo(1));
            Assert.That(document.Events(1).Single(item => EditorDocument.Type(item) == "SetSpeed")
                ["beatsPerMinute"]!.Value<double>(), Is.EqualTo(240));
            Assert.That(document.Events(2).Single(item => EditorDocument.Type(item) == "SetSpeed")
                ["beatsPerMinute"]!.Value<double>(), Is.EqualTo(300));
            Assert.That(document.Events(4), Does.Contain(bookmark));
            Assert.That(document.SnapshotForPlayback().actions.Count, Is.EqualTo(eventsBefore + 1));
        });

        document.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(document.LastFloor, Is.EqualTo(anglesBefore));
            Assert.That(document.Events(1), Does.Contain(oldSpeed));
            Assert.That(document.Events(2), Does.Contain(bookmark));
            Assert.That(document.SnapshotForPlayback().actions.Count, Is.EqualTo(eventsBefore));
        });
    }

    [Test]
    public void BpmFollowsFloorAndOffsetOrderEvenWhenOlderChangesWereAppendedLast()
    {
        var root = BranchCompositionTests.MainChart();
        root["actions"] = JArray.Parse("""
            [
                {"floor":3,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":1120},
                {"floor":4,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":2,"angleOffset":90},
                {"floor":4,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":300,"angleOffset":0},
                {"floor":4,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":1.5,"angleOffset":0},
                {"floor":1,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":3136},
                {"floor":2,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":0.5},
                {"floor":3,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":999,"active":false}
            ]
            """);
        var document = EditorDocument.FromRoot(null, root);

        Assert.Multiple(() =>
        {
            Assert.That(document.BpmAt(2), Is.EqualTo(1568));
            Assert.That(document.BpmAt(3), Is.EqualTo(1120));
            Assert.That(document.BpmAt(4), Is.EqualTo(900));
        });

        Assert.That(document.InsertFrequencyTrack(4, [45, 135], 450, null), Is.True);
        Assert.That(document.BpmAt(4), Is.EqualTo(450));
        document.Undo();
        Assert.That(document.BpmAt(4), Is.EqualTo(900));
    }

    [Test]
    public void EffectiveBpmAccountsForAbsoluteAndMultiplierSetSpeedEvents()
    {
        var document = EditorDocument.FromRoot(null, new JObject
        {
            ["settings"] = new JObject { ["bpm"] = 120, ["pitch"] = 100 },
            ["angleData"] = new JArray(0, 90, 90, 0),
            ["actions"] = new JArray(
                JObject.Parse("""{"floor":1,"eventType":"SetSpeed","speedType":"Bpm","beatsPerMinute":180}"""),
                JObject.Parse("""{"floor":2,"eventType":"SetSpeed","speedType":"Multiplier","bpmMultiplier":1.5}""")),
            ["decorations"] = new JArray()
        });

        Assert.Multiple(() =>
        {
            Assert.That(document.BpmAt(0), Is.EqualTo(120));
            Assert.That(document.BpmAt(1), Is.EqualTo(180));
            Assert.That(document.BpmAt(2), Is.EqualTo(270));
        });
    }
}
