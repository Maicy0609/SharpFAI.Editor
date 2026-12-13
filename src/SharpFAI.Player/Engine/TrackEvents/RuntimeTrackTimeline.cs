using SharpFAI.Player.Engine.Events;
using OpenTK.Mathematics;
using SharpFAI.Framework;
using SharpFAI.Serialization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Scheduled = SharpFAI.Player.Engine.ScheduledEvent<SharpFAI.Player.Engine.Events.TrackRangeEvent>;

namespace SharpFAI.Player.Engine;

internal sealed class RuntimeTrackTimeline
{
    private readonly record struct AnchorSample(double Time, int Floor, int Neighbor);

    private readonly record struct ColorTransition(Vector4 From, float Glow, TrackTiming Timing);

    private sealed record SeekCheckpoint(KeyValuePair<int, TrackMotion>[] Motion,
        KeyValuePair<int, ColorTransition>[] Colors, FloorTrackState[]? States);

    internal readonly record struct MotionBounds(Vector2 MinOffset, Vector2 MaxOffset,
        Vector2 MinScale, Vector2 MaxScale, bool Overshoots)
    {
        public MotionBounds Include(Vector2 offset, Vector2 scale, bool overshoots) =>
            new(Vector2.ComponentMin(MinOffset, offset), Vector2.ComponentMax(MaxOffset, offset),
                Vector2.ComponentMin(MinScale, scale), Vector2.ComponentMax(MaxScale, scale), Overshoots || overshoots);
    }

    private readonly IReadOnlyList<FloorTrackState> _baseline;
    private readonly FloorTrackStateTable? _recoloredStates;
    private readonly TrackAnimationWindow[] _animation;
    private readonly IReadOnlyList<Floor> _floors;
    private readonly double[] _entries;
    private readonly double[]? _floorBpms;
    private readonly double _pitch;
    private readonly Scheduled[] _events;
    private readonly FloorTimeRange[] _visibility;
    private readonly AnchorSample[] _anchors;
    private int _nextAnchor;
    internal TriggeredEventSchedule<TrackRangeEvent> Triggers { get; }
    private readonly Dictionary<int, TrackMotion> _motion = [];
    private readonly Dictionary<int, ColorTransition> _colors = [];
    private SeekCheckpoint[] _seekCheckpoints = [];
    private int _checkpointStride;
    private int _nextEvent;
    private double _time = double.NegativeInfinity;

    public RuntimeTrackTimeline(IReadOnlyList<PlaybackEvent> events, IReadOnlyList<Floor> floors, IReadOnlyList<FloorTrackState> baseline,
        double[] entries, double pitch, double[]? floorBpms = null)
    {
        _baseline = baseline;
        _floors = floors;
        _entries = entries;
        _floorBpms = floorBpms;
        _pitch = pitch;
        _animation = new TrackAnimationWindow[floors.Count];
        _visibility = new FloorTimeRange[floors.Count];
        List<AnchorSample> anchors = [];
        for (int i = 0; i < floors.Count; i++)
        {
            var window = _animation[i] = CreateAnimation(i);
            if (window.Appear == TrackAnimation.Extend && i > 0)
                anchors.Add(new(window.AppearStart, i, i - 1));
            if (window.Disappear == TrackAnimation.Retract && i + 1 < floors.Count)
                anchors.Add(new(window.DisappearStart, i, i + 1));

            bool reappears = window.AppearStart > window.DisappearStart &&
                (window.Disappear == TrackAnimation.Fade ? window.Appear == TrackAnimation.Fade : window.Grows);
            _visibility[i] = new(window.Appear == TrackAnimation.Fade ? window.AppearStart : double.NegativeInfinity,
                window.Disappear == TrackAnimation.None || window.Scatters || reappears
                    ? double.PositiveInfinity : window.DisappearStart + window.Duration);
        }
        _anchors = anchors.OrderBy(a => a.Time).ToArray();

        _events = TimedEventSchedule.Build<TrackRangeEvent>(events, floors, entries, floorBpms);
        foreach (var entry in _events)
        {
            if (entry.Event is not MoveTrack move) continue;
            bool opacity = move.Enabled("opacity", move.Opacity) is float alpha && float.IsFinite(alpha);
            bool scale = move.Enabled("scale", move.Scale) is { } size && (size.X.HasValue || size.Y.HasValue);
            if (!opacity && !scale) continue;
            // Input and judgment tags can shift a move to another time in the song.
            bool tagged = !string.IsNullOrWhiteSpace(move.EventTag);
            var (start, end, step) = ResolveRange(entry);
            for (long floor = start; floor <= end; floor += step)
            {
                ref readonly var window = ref _animation[floor];
                ref var visibility = ref _visibility[floor];
                if (opacity && window.Appear == TrackAnimation.Fade)
                    visibility = visibility with { Start = tagged ? double.NegativeInfinity : Math.Min(visibility.Start, entry.Timing.Start) };
                bool restores = window.Disappear == TrackAnimation.Fade ? opacity : scale;
                if (restores && (tagged || entry.Timing.Start >= window.DisappearStart))
                    visibility = visibility with { End = double.PositiveInfinity };
            }
        }
        Triggers = new(_events);
        Triggers.Changed += (first, time) =>
        {
            while (_nextAnchor > 0 && _anchors[_nextAnchor - 1].Time >= time) _nextAnchor--;
            if (first < _nextEvent)
                Reset();
        };
        if (Array.Exists(_events, item => item.Event is RecolorTrack))
        {
            _recoloredStates = new FloorTrackStateTable(baseline.Count);
            for (int i = 0; i < baseline.Count; i++) _recoloredStates.Initialize(i, baseline[i]);
        }
    }

    public IReadOnlyList<FloorTrackState> States => _recoloredStates ?? _baseline;
    internal IReadOnlyList<FloorTrackState> Baseline => _baseline;
    public int MaterialRevision { get; private set; }

    private TrackAnimationWindow CreateAnimation(int floor) => TrackAnimationWindow.Create(floor, _baseline[floor],
        _floors, _entries, _pitch, _floorBpms?[floor] ?? _floors[floor].bpm);

    public FloorTimeRange VisibilityAt(int floor) => _visibility[floor];

    public Dictionary<int, MotionBounds> GetMotionBounds(CancellationToken token)
    {
        Dictionary<int, MotionBounds> result = [];
        foreach (Scheduled item in _events)
        {
            token.ThrowIfCancellationRequested();
            if (item.Event is not MoveTrack move)
            {
                continue;
            }
            EventVector? position = move.Enabled("positionOffset", move.PositionOffset);
            EventVector? scale = move.Enabled("scale", move.Scale);
            if (position is null && scale is null)
            {
                continue;
            }

            (int start, int end, long step) = ResolveRange(item);
            float spacing = Floor.length * 2f * _baseline[start].LengthRatio;
            bool overshoots = item.Timing.Ease is EventEnums.Ease.InBack or EventEnums.Ease.OutBack or EventEnums.Ease.InOutBack
                or EventEnums.Ease.InElastic or EventEnums.Ease.OutElastic or EventEnums.Ease.InOutElastic;
            Vector2 offset = new Vector2(position?.X ?? 0f, position?.Y ?? 0f) * spacing;
            for (long floor = start; floor <= end; floor += step)
            {
                int i = (int)floor;
                Vector2 baseline = _baseline[i].Transform.Scale;
                MotionBounds bounds = result.GetValueOrDefault(i, new MotionBounds(Vector2.Zero, Vector2.Zero, baseline, baseline, false));
                Vector2 size = new((scale?.X ?? baseline.X * 100f) / 100f, (scale?.Y ?? baseline.Y * 100f) / 100f);
                result[i] = bounds.Include(offset, size, overshoots);
            }
        }
        return result;
    }

    public HashSet<FloorMaterial>?[] PrepareMaterials(CancellationToken token)
    {
        Dictionary<int, FloorTrackState> states = [];
        HashSet<FloorMaterial>?[] materials = new HashSet<FloorMaterial>?[_baseline.Count];
        foreach (Scheduled item in _events)
        {
            token.ThrowIfCancellationRequested();
            if (item.Event is not RecolorTrack recolor)
            {
                continue;
            }

            (int start, int end, long step) = ResolveRange(item);
            for (long floor = start; floor <= end; floor += step)
            {
                int i = (int)floor;
                FloorTrackState current = states.GetValueOrDefault(i, _baseline[i]);
                FloorMaterial previous = current.Material;
                states[i] = current.ApplyColorFields(recolor, recolor, start);
                FloorMaterial next = states[i].Material;
                if (next != previous)
                {
                    (materials[i] ??= [_baseline[i].Material]).Add(next);
                }
            }
        }

        return materials;
    }

    public void Reset()
    {
        if (_nextEvent != 0)
        {
            foreach (int floor in _colors.Keys)
            {
                _recoloredStates![floor] = _baseline[floor];
            }
            _motion.Clear();
            _colors.Clear();
            MaterialRevision++;
            _nextEvent = 0;
        }

        _time = double.NegativeInfinity;
    }

    internal void PrepareSeekCheckpoints(CancellationToken token)
    {
        if (_events.Length < 1024 || Triggers.HasBindings)
            return;

        const int budget = 48 * 1024 * 1024;
        bool hasRecolors = !ReferenceEquals(States, _baseline);
        int bytesPerFloor = Unsafe.SizeOf<KeyValuePair<int, TrackMotion>>() + (hasRecolors
            ? Unsafe.SizeOf<KeyValuePair<int, ColorTransition>>() + Unsafe.SizeOf<FloorTrackState>() : 0);
        int count = (int)Math.Min(48, budget / ((long)bytesPerFloor * _baseline.Count));
        if (count == 0)
            return;
        _checkpointStride = Math.Max(128, _events.Length / (count + 1) + 1);
        var checkpoints = new SeekCheckpoint[_events.Length / _checkpointStride];
        int previousRevision = MaterialRevision;
        try
        {
            for (int i = 0; i < checkpoints.Length; i++)
            {
                int end = (i + 1) * _checkpointStride;
                while (_nextEvent < end)
                {
                    token.ThrowIfCancellationRequested();
                    Trigger(_events[_nextEvent++]);
                }
                checkpoints[i] = new SeekCheckpoint(_motion.ToArray(), _colors.ToArray(),
                    _colors.Count == 0 ? null : States.ToArray());
            }
            _seekCheckpoints = checkpoints;
        }
        finally
        {
            Reset();
            MaterialRevision = previousRevision;
        }
    }

    public void Advance(double time)
    {
        var active = Triggers.Active;
        bool rewind = time < _time && _nextEvent > 0 && active[_nextEvent - 1].Timing.Start > time;
        if (!Triggers.HasBindings && _seekCheckpoints.Length > 0 &&
            (rewind || (_nextEvent + _checkpointStride < active.Count &&
                active[_nextEvent + _checkpointStride].Timing.Start <= time)))
        {
            int due = 0, end = active.Count;
            while (due < end)
            {
                int middle = (due + end) >> 1;
                if (active[middle].Timing.Start <= time)
                    due = middle + 1;
                else
                    end = middle;
            }
            int checkpoints = Math.Min(due / _checkpointStride, _seekCheckpoints.Length);
            if (checkpoints > 0 && (rewind || checkpoints * _checkpointStride >= _nextEvent + 128))
            {
                Reset();
                var checkpoint = _seekCheckpoints[checkpoints - 1];
                foreach (var item in checkpoint.Motion)
                    _motion.Add(item.Key, item.Value);
                foreach (var item in checkpoint.Colors)
                    _colors.Add(item.Key, item.Value);
                if (checkpoint.States is { } states)
                    for (int i = 0; i < states.Length; i++) _recoloredStates![i] = states[i];
                _nextEvent = checkpoints * _checkpointStride;
                MaterialRevision++;
                rewind = false;
            }
        }
        if (rewind)
            Reset();

        while (_nextEvent < active.Count && active[_nextEvent].Timing.Start <= time)
        {
            Scheduled item = active[_nextEvent++];
            Trigger(item);
        }

        CaptureAnchors(time);
        _time = time;
    }

    private void CaptureAnchors(double until)
    {
        // Freeze the neighbor position before a subsequent move can overwrite its tween.
        // Samples remain valid across seeks until the trigger schedule changes.
        while (_nextAnchor < _anchors.Length && _anchors[_nextAnchor].Time <= until)
        {
            var (time, floor, neighbor) = _anchors[_nextAnchor++];
            var delta = _floors[neighbor].position - _floors[floor].position;
            var offset = new Vector2(delta.X, delta.Y) + TransformAt(neighbor, time, false).Transform.Offset;
            ref var window = ref _animation[floor];
            window = neighbor < floor ? window with { AppearOffset = offset } : window with { DisappearOffset = offset };
        }
    }

    public (FloorRenderTransform Transform, float Opacity) TransformAt(int floor, double time, bool hidePassed)
    {
        FloorTrackState basis = _baseline[floor];
        ref readonly var animation = ref _animation[floor];
        ref readonly var motion = ref CollectionsMarshal.GetValueRefOrNullRef(_motion, floor);
        bool hasMotion = !Unsafe.IsNullRef(in motion);
        bool hidden = basis.Hidden || (hidePassed && time >= animation.NextEntry);
        if (!hasMotion && animation.Appear == TrackAnimation.None &&
            (animation.Disappear == TrackAnimation.None || time < animation.DisappearStart))
            return (basis.Transform, hidden ? 0f : basis.Opacity);
        var pose = animation.Evaluate(hasMotion ? motion : default, basis, time);
        return (pose.Transform, hidden ? 0f : pose.Opacity);
    }

    public (Vector2 Offset, float Rotation) PlanetMotionAt(int floor, double time)
    {
        FloorTrackState basis = _baseline[floor];
        if (!basis.StickToFloors)
        {
            return default;
        }

        TrackMotion motion = _motion.GetValueOrDefault(floor);
        Vector2 baseline = basis.Transform.Offset;
        return (new Vector2(motion.X?.At(time) ?? baseline.X, motion.Y?.At(time) ?? baseline.Y),
            motion.Rotation?.At(time) ?? basis.Transform.Rotation);
    }

    internal bool TryGetStaticPlanetMotion(int floor, double until, out Vector2 offset, out float rotation)
    {
        offset = default;
        rotation = 0;
        FloorTrackState basis = _baseline[floor];
        if (!basis.StickToFloors) return true;
        // A due event can start a new motion inside the sampled interval. Let the
        // ordinary pose evaluator handle that interval and all animated anchors.
        var active = Triggers.Active;
        if (_nextEvent < active.Count && active[_nextEvent].Timing.Start <= until) return false;
        if (_motion.TryGetValue(floor, out TrackMotion motion) &&
            (motion.X.HasValue || motion.Y.HasValue || motion.Rotation.HasValue)) return false;
        offset = basis.Transform.Offset;
        rotation = basis.Transform.Rotation;
        return true;
    }

    public Vector4 ColorAt(int floor, double time, float volume = 0f)
    {
        Vector4 target = States[floor].EvaluateColor(floor, (float)time, volume);
        return _colors.TryGetValue(floor, out ColorTransition color)
            ? Vector4.Lerp(color.From, target, color.Timing.Progress(time))
            : target;
    }

    public float GlowAt(int floor, double time)
    {
        float target = States[floor].GlowMultiplier;
        return _colors.TryGetValue(floor, out ColorTransition color)
            ? color.Glow + (target - color.Glow) * color.Timing.Progress(time)
            : target;
    }

    public FloorAppearance AppearanceAt(int floor, double time, float opacity, float volume, Vector4? colorOverride)
    {
        FloorTrackState state = States[floor];
        Vector4 color = colorOverride ?? state.EvaluateColor(floor, (float)time, volume);
        float glow = state.GlowMultiplier;
        if (_colors.TryGetValue(floor, out ColorTransition transition))
        {
            float progress = transition.Timing.Progress(time);
            if (colorOverride is null)
                color = Vector4.Lerp(transition.From, color, progress);
            glow = transition.Glow + (glow - transition.Glow) * progress;
        }
        return new FloorAppearance(color, opacity, glow);
    }

    private void Move(int floor, Vector2? position, Vector2? scale, float? rotation, float? opacity,
        in TrackTiming timing)
    {
        FloorTrackState basis = _baseline[floor];
        ref var motion = ref CollectionsMarshal.GetValueRefOrAddDefault(_motion, floor, out _);
        var (from, fromOpacity) = _animation[floor].Evaluate(motion, basis, timing.Start, replacing: true);
        if (position is Vector2 offset)
        {
            Vector2 target = basis.Transform.Offset + offset;
            if (float.IsFinite(target.X)) motion.X = new TrackTween(from.Offset.X, target.X, timing);
            if (float.IsFinite(target.Y)) motion.Y = new TrackTween(from.Offset.Y, target.Y, timing);
        }
        if (scale is Vector2 size)
        {
            if (float.IsFinite(size.X)) motion.ScaleX = new TrackTween(from.Scale.X, size.X, timing);
            if (float.IsFinite(size.Y)) motion.ScaleY = new TrackTween(from.Scale.Y, size.Y, timing);
        }
        if (rotation is float angle && float.IsFinite(angle))
            motion.Rotation = new TrackTween(from.Rotation, angle, timing);
        if (opacity is float alpha && float.IsFinite(alpha))
            motion.Opacity = new TrackTween(fromOpacity, alpha, timing);
    }

    private void Recolor(int floor, RecolorTrack item, int anchor, in TrackTiming timing)
    {
        FloorTrackState previous = States[floor];
        FloorTrackState next = previous.ApplyColorFields(item, item, anchor).WithDisplayColor(floor);
        if (next == previous)
        {
            return;
        }

        _colors[floor] = new ColorTransition(ColorAt(floor, timing.Start), GlowAt(floor, timing.Start), timing);
        _recoloredStates![floor] = next;
        if (previous.Material != next.Material)
        {
            MaterialRevision++;
        }
    }

    private void Trigger(in Scheduled item)
    {
        CaptureAnchors(item.Timing.Start);
        TrackRangeEvent track = item.Event;
        (int start, int end, long step) = ResolveRange(item);
        if (track is MoveTrack move)
        {
            float spacing = Floor.length * 2f * _baseline[start].LengthRatio;
            Vector2? position = ToVector(move.Enabled("positionOffset", move.PositionOffset)) * spacing;
            Vector2? scale = ToVector(move.Enabled("scale", move.Scale)) / 100f;
            float? rotation = move.Enabled("rotationOffset", move.RotationOffset) * (MathF.PI / 180f);
            float? opacity = move.Enabled("opacity", move.Opacity) / 100f;
            for (long floor = start; floor <= end; floor += step)
            {
                Move((int)floor, position, scale, rotation, opacity, item.Timing);
            }
        }
        else if (track is RecolorTrack recolor)
        {
            for (long floor = start; floor <= end; floor += step)
            {
                Recolor((int)floor, recolor, start, item.Timing);
            }
        }
    }

    private (int Start, int End, long Step) ResolveRange(in Scheduled item)
    {
        TrackRangeEvent track = item.Event;
        int last = _baseline.Count - 1;
        int start = track.Enabled("startTile", track.StartTile)?.Resolve(item.Anchor, last) ?? item.Anchor;
        int end = track.Enabled("endTile", track.EndTile)?.Resolve(item.Anchor, last) ?? item.Anchor;
        if (end < start)
        {
            (start, end) = (end, start);
        }

        long step = 1L + Math.Max(0, track.Enabled("gapLength", track.GapLength) ?? 0);
        return (start, end, step);
    }

    private static Vector2? ToVector(EventVector? value) => value is EventVector vector
        ? new Vector2(vector.X ?? float.NaN, vector.Y ?? float.NaN)
        : null;
}
