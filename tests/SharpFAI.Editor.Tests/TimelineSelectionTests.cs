using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Engine;

namespace SharpFAI.Editor.Tests;

public sealed class TimelineSelectionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Set(EditorWindow editor, string field, object? value) =>
        typeof(EditorWindow).GetField(field, Private)!.SetValue(editor, value);

    private static void Call(EditorWindow editor, string method, params object?[] args) =>
        typeof(EditorWindow).GetMethod(method, Private)!.Invoke(editor, args);

    private delegate void SyncRange(ReadOnlySpan<double> times, double duration);

    [TestCase(1, 3, 1, 3)]
    [TestCase(1.1, 3, 2, 3)]
    [TestCase(1, 2, 1, 1)]
    [TestCase(3.1, 4, 5, 4)]
    public void ManualRangeIncludesAllHitsFromAUpToButNotIncludingB(double start, double end, int first, int last)
    {
        Assert.That(TimelineFloorTimes.InRange([0, 1, 2, 2, 3], start, end), Is.EqualTo((first, last)));
    }

    [Test]
    public void RemovingTheTileRangeSelectionClearsItsYellowTimelineRange()
    {
        var editor = (EditorWindow)RuntimeHelpers.GetUninitializedObject(typeof(EditorWindow));
        var timeline = new Timeline { PlaybackRange = new PlaybackRange(1, 3) };
        Set(editor, "_chartTimeline", timeline);
        Set(editor, "_timelineSelectedFloors", (1, 2));
        Set(editor, "_hasFloorSelection", false);
        Set(editor, "_inspectDecoration", false);
        Set(editor, "_rangeAnchor", null);

        typeof(EditorWindow).GetMethod("SyncSelectedFloorRange", Private)!.CreateDelegate<SyncRange>(editor)
            ([0d, 1d, 2d, 3d], 4d);

        Assert.That(timeline.PlaybackRange, Is.Null);
        Assert.That(Get<(int First, int Last)?>(editor, "_timelineSelectedFloors"), Is.Null);
    }

    [Test]
    public void CancellingSelectionDoesNotClearAnIndependentManualRange()
    {
        var editor = (EditorWindow)RuntimeHelpers.GetUninitializedObject(typeof(EditorWindow));
        var timeline = new Timeline { PlaybackRange = new PlaybackRange(1, 3) };
        Set(editor, "_chartTimeline", timeline);
        Set(editor, "_timelineSelectedFloors", null);
        Set(editor, "_hasFloorSelection", true);
        Set(editor, "_inspectDecoration", false);
        Set(editor, "_rangeAnchor", null);
        Set(editor, "_selectedDecorations", new HashSet<JObject>());

        Call(editor, "CancelFloorSelection");

        Assert.That(timeline.PlaybackRange, Is.EqualTo(new PlaybackRange(1, 3)));
        Assert.That(Get<bool>(editor, "_hasFloorSelection"), Is.False);
    }

    [Test]
    public void EscapeCancellationClearsSelectionAndDerivedRange()
    {
        var editor = (EditorWindow)RuntimeHelpers.GetUninitializedObject(typeof(EditorWindow));
        var timeline = new Timeline { PlaybackRange = new PlaybackRange(1, 3) };
        Set(editor, "_chartTimeline", timeline);
        Set(editor, "_timelineSelectedFloors", (1, 2));
        Set(editor, "_hasFloorSelection", true);
        Set(editor, "_inspectDecoration", false);
        Set(editor, "_rangeAnchor", 2);
        Set(editor, "_selectedDecorations", new HashSet<JObject>());

        Call(editor, "CancelFloorSelection");

        Assert.That(timeline.PlaybackRange, Is.Null);
        Assert.That(Get<bool>(editor, "_hasFloorSelection"), Is.False);
        Assert.That(Get<int?>(editor, "_rangeAnchor"), Is.Null);
    }

    private static T Get<T>(EditorWindow editor, string field) =>
        (T)typeof(EditorWindow).GetField(field, Private)!.GetValue(editor)!;
}
