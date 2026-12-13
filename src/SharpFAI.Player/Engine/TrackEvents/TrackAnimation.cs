using OpenTK.Mathematics;
using SharpFAI.Framework;
using Ease = SharpFAI.Serialization.EventEnums.Ease;

namespace SharpFAI.Player.Engine;

internal enum TrackAnimation
{
    None, Assemble, Assemble_Far, Extend, Grow, Grow_Spin, Fade, Drop, Rise,
    Scatter, Scatter_Far, Retract, Shrink, Shrink_Spin,
}

/// <summary>Per-floor appear and disappear windows in song seconds.</summary>
internal readonly record struct TrackAnimationWindow(
    TrackAnimation Appear,
    TrackAnimation Disappear,
    double AppearStart,
    double AppearDuration,
    double DisappearStart,
    double Duration,
    double NextEntry,
    Vector2 AppearOffset,
    Vector2 DisappearOffset,
    float AppearRotation,
    float DisappearRotation)
{
    // World distances do not depend on the chart's tile shape.
    public const float NearDistance = 400f;
    public const float FarDistance = 800f;

    public static TrackAnimationWindow Create(
        int i, FloorTrackState state, IReadOnlyList<Floor> floors, double[] entries, double pitch, double bpm)
    {
        double beat = bpm > 1e-6 ? 60.0 / bpm : 0.5;
        double referenceBeat = state.AnimationReferenceBpm > 1e-6 ? 60.0 / state.AnimationReferenceBpm : beat;
        double duration = Math.Min(beat * 0.5, 0.5 * pitch);
        bool hasNext = i + 1 < floors.Count;
        double nextEntry = hasNext ? entries[i + 1] : double.PositiveInfinity;
        double lead = state.BeatsAhead * referenceBeat;
        bool fall = state.Appear is TrackAnimation.Drop or TrackAnimation.Rise;
        double appearDuration = fall ? Math.Max(0, lead) : duration;
        double authoredStart = entries[i] - lead * (fall ? 2 : 1);
        double chartStart = entries[0];
        // The opening group is already in place during an audio lead-in before the chart clock starts.
        double appearStart = chartStart > 0 && authoredStart <= chartStart
            ? -appearDuration : Math.Max(chartStart, authoredStart);
        Vector2 appearOffset = state.Appear switch
        {
            TrackAnimation.Drop => new(0, FarDistance),
            TrackAnimation.Rise => new(0, -FarDistance),
            TrackAnimation.Assemble => Spread(i, 3, NearDistance),
            TrackAnimation.Assemble_Far => Spread(i, 3, FarDistance),
            TrackAnimation.Extend when i > 0 => Delta(i - 1),
            _ => default,
        };
        Vector2 disappearOffset = state.Disappear switch
        {
            TrackAnimation.Scatter => Spread(i, 0, NearDistance),
            TrackAnimation.Scatter_Far => Spread(i, 0, FarDistance),
            TrackAnimation.Retract when hasNext => Delta(i + 1),
            _ => default,
        };
        float angle = MathHelper.DegreesToRadians(75f);
        return new TrackAnimationWindow(state.Appear, state.Disappear, appearStart, appearDuration,
            nextEntry + state.BeatsBehind * referenceBeat, duration, nextEntry,
            appearOffset, disappearOffset, Noise(i, 5) * angle, Noise(i, 2) * angle);

        Vector2 Delta(int neighbor)
        {
            var delta = floors[neighbor].position - floors[i].position;
            return new Vector2(delta.X, delta.Y);
        }
    }

    public bool Scatters => Disappear is TrackAnimation.Scatter or TrackAnimation.Scatter_Far;
    public bool Grows => Appear is TrackAnimation.Extend or TrackAnimation.Grow or TrackAnimation.Grow_Spin
        or TrackAnimation.Drop or TrackAnimation.Rise;

    // Layer the two effects onto a local copy of the latest MoveTrack channels. Sampling
    // a floor is independent of the previous frame, including when scrubbing backwards.
    public (FloorRenderTransform Transform, float Opacity) Evaluate(TrackMotion motion, in FloorTrackState basis,
        double time, bool replacing = false)
    {
        FloorRenderTransform initial = basis.Transform;
        float opacity = basis.Opacity;
        if (Appear != TrackAnimation.None)
        {
            if (Grows) initial = initial with { Scale = Vector2.Zero };
            if (Appear != TrackAnimation.Extend) initial = initial with { Offset = initial.Offset + AppearOffset };
            if (Appear is TrackAnimation.Assemble or TrackAnimation.Assemble_Far)
                initial = initial with { Rotation = AppearRotation };
            if (Appear == TrackAnimation.Grow_Spin) initial = initial with { Rotation = -MathF.PI };
            if (Appear == TrackAnimation.Fade) opacity = 0f;
        }

        // A negative beatsBehind can schedule the exit first.
        bool exit = Disappear != TrackAnimation.None && time >= DisappearStart && double.IsFinite(DisappearStart);
        if (exit && DisappearStart < AppearStart) Exit(ref motion, initial, opacity);
        if (Appear != TrackAnimation.None && time >= AppearStart) Enter(ref motion, initial, basis.Transform.Offset);
        if (exit && DisappearStart >= AppearStart) Exit(ref motion, initial, opacity);

        return (new FloorRenderTransform(
            new Vector2(Value(motion.X, initial.Offset.X), Value(motion.Y, initial.Offset.Y)),
            new Vector2(Value(motion.ScaleX, initial.Scale.X), Value(motion.ScaleY, initial.Scale.Y)),
            Value(motion.Rotation, initial.Rotation, shared: true)), Value(motion.Opacity, opacity, shared: true));

        float Value(TrackTween? channel, float fallback, bool shared = false)
        {
            if (channel is not { } tween) return fallback;
            // A new move completes prior moves and the shared rotation/opacity tweens.
            return replacing && (shared || !tween.Animation) ? tween.To : tween.At(time);
        }
    }

    private void Enter(ref TrackMotion motion, FloorRenderTransform initial, Vector2 origin)
    {
        bool fall = Appear is TrackAnimation.Drop or TrackAnimation.Rise;
        bool extend = Appear == TrackAnimation.Extend;
        TrackTiming timing = new(AppearStart, AppearDuration, fall ? Ease.Linear : Ease.OutSine);
        Animate(ref motion.X, initial.Offset.X, origin.X, timing, from: extend ? AppearOffset.X : null);
        Animate(ref motion.Y, initial.Offset.Y, origin.Y, timing, from: extend ? AppearOffset.Y : null);
        if (Grows)
        {
            TrackTiming scale = new(AppearStart, fall ? AppearDuration / 8 : AppearDuration, extend ? Ease.OutSine : Ease.OutQuad);
            Animate(ref motion.ScaleX, 0, 1, scale, from: extend ? 0 : null);
            Animate(ref motion.ScaleY, 0, 1, scale, from: extend ? 0 : null);
        }
        if (extend || Appear is TrackAnimation.Assemble or TrackAnimation.Assemble_Far or TrackAnimation.Grow_Spin)
            Animate(ref motion.Rotation, initial.Rotation, 0, timing, shared: true, from: extend ? 0 : null);
        if (Appear == TrackAnimation.Fade)
            Animate(ref motion.Opacity, 0, 1, timing with { Ease = Ease.Linear }, shared: true);
    }

    private void Exit(ref TrackMotion motion, FloorRenderTransform initial, float opacity)
    {
        TrackTiming timing = new(DisappearStart, Duration, Ease.OutSine);
        if (Scatters || Disappear == TrackAnimation.Retract)
        {
            Animate(ref motion.X, initial.Offset.X, DisappearOffset.X, timing, relative: Scatters);
            Animate(ref motion.Y, initial.Offset.Y, DisappearOffset.Y, timing, relative: Scatters);
        }
        if (Disappear is TrackAnimation.Retract or TrackAnimation.Shrink or TrackAnimation.Shrink_Spin)
        {
            TrackTiming scale = Disappear == TrackAnimation.Retract ? timing : timing with { Ease = Ease.OutQuad };
            Animate(ref motion.ScaleX, initial.Scale.X, 0, scale);
            Animate(ref motion.ScaleY, initial.Scale.Y, 0, scale);
        }
        if (Scatters || Disappear == TrackAnimation.Shrink_Spin)
            Animate(ref motion.Rotation, initial.Rotation, Scatters ? DisappearRotation : -MathF.PI, timing, shared: true);
        if (Disappear == TrackAnimation.Fade)
            Animate(ref motion.Opacity, opacity, 0, timing with { Ease = Ease.Linear }, shared: true);
    }

    private static void Animate(ref TrackTween? channel, float initial, float target, TrackTiming timing,
        bool shared = false, bool relative = false, float? from = null)
    {
        if (channel is { Animation: false } move && move.Timing.Start >= timing.Start) return;
        float start = from ?? (shared ? channel?.To : channel?.At(timing.Start)) ?? initial;
        channel = new TrackTween(start, relative ? start + target : target, timing, Animation: true);
    }

    private static Vector2 Spread(int index, int axis, float distance) =>
        new(Noise(index, axis) * distance, Noise(index, axis + 1) * distance);

    private static float Noise(int index, int axis)
    {
        uint value = unchecked((uint)index * 0x9e3779b9u + (uint)(axis + 1) * 0x85ebca6bu);
        value ^= value >> 16;
        value *= 0x7feb352du;
        value ^= value >> 15;
        return (value & 0xffffu) / 32767.5f - 1f;
    }
}

internal readonly record struct TrackTween(float From, float To, TrackTiming Timing, bool Animation = false)
{
    public float At(double time) => time >= Timing.Start + Timing.Duration ? To : From + (To - From) * Timing.Progress(time);
}

internal struct TrackMotion
{
    public TrackTween? X, Y, ScaleX, ScaleY, Rotation, Opacity;
}
