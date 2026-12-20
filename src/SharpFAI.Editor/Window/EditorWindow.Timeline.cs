using System.Globalization;
using ImGui4NET;
using OpenTK.Mathematics;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Inspector;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Timing;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Engine;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private readonly Timeline _chartTimeline = new() { TrackCount = 1 };
    private bool _showTimeline = true;
    private PlaybackRange? _loopingSelection;
    private (int First, int Last)? _timelineSelectedFloors;
    private double? _rangePreviewTime;
    private EditorDocument? _timelineDocument;
    private LevelRenderer.PlaybackTimeline? _timelineTiming;
    private EditorBeatClock? _beatClock;
    private EditorTimeSignatures? _timelineBeatMeters;
    private EditorTimeSignatures? _effectiveTimelineMeters;
    private double _timelineDuration;
    private int _timelineFloor;
    private int? _timelineRangeAnchor;
    private double _lastTimelinePosition = double.NaN;
    private double _meterBeat;
    private int _meterNumerator = 4;
    private string? _meterNumeratorDraft;
    private int _meterDenominator = 4;
    private string _meterBpmDraft = "";
    private float TimelineTimeRulerHeight => Math.Max(20 * _uiScale, ImGui.GetTextLineHeight() + 6);
    private float TimelineBandHeight => Math.Max(18 * _uiScale, ImGui.GetTextLineHeight() + 4);
    private float TimelineWaveformHeight => _chartTimeline.Waveform is null ? 0f : TimelineBandHeight;
    private float TimelineRulerHeight => TimelineTimeRulerHeight + TimelineWaveformHeight + 2 * TimelineBandHeight;
    private float TimelineFloorHeight => Math.Max(21 * _uiScale, ImGui.GetTextLineHeight() + 4);
    private float TimelineContentHeight => TimelineHeight(TimelineTrackCount);
    private float TimelineHeight(int trackCount) => TimelineRulerHeight + TimelineFloorHeight * trackCount +
        (_applicationSettings.ShowTimelineEffectEvents && HasTimelineSnapshot ? _chartTimeline.CameraCurveHeight : 0f);
    private bool HasTimelineSnapshot => _timelineDocument == _document && _timelineTiming is not null;

    private float DrawChartTimeline(LevelRenderer? renderer, bool editing, int trackCount, float contentBottom)
    {
        _chartTimeline.Theme = _uiTheme;
        if (!_showTimeline)
        {
            _chartTimeline.CancelFloorDrag();
            _chartTimeline.CloseCameraCurves();
            EndTimelineRangePreview();
            return 0;
        }

        if (renderer?.EditorTiming is { } currentTiming)
            UpdateTimelineSnapshot(renderer, currentTiming, editing);
        UpdateCameraCurveSnapshot(renderer);

        _chartTimeline.RulerHeight = TimelineRulerHeight;
        _chartTimeline.TimeRulerHeight = TimelineTimeRulerHeight;
        _chartTimeline.WaveformHeight = TimelineWaveformHeight;
        _chartTimeline.TimeSignatureHeight = TimelineBandHeight;
        _chartTimeline.TrackHeight = TimelineFloorHeight;
        _chartTimeline.TrackCount = trackCount;
        if (_showPalette) ImGui.Separator();
        if (!HasTimelineSnapshot)
        {
            _chartTimeline.CancelFloorDrag();
            EndTimelineRangePreview();
            var origin = ImGui.GetCursorScreenPos();
            float extra = AvailableTimelineHeight(trackCount, contentBottom);
            var size = WidgetDraw.V2(Math.Max(1, ImGui.GetContentRegionAvail().x), TimelineHeight(trackCount) + extra);
            var end = WidgetDraw.V2(origin.x + size.x, origin.y + size.y);
            var draw = ImGui.GetWindowDrawList();
            float rounding = ImGui.GetStyle()->FrameRounding;
            WidgetDraw.Panel(draw, origin, end, WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_ChildBg), rounding);
            WidgetDraw.Outline(draw, origin, end, WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_Border), rounding);
            string message = PlaybackLoadingStatus(_playback);
            ImDrawList.PushClipRect(draw, origin, end, 1);
            WidgetDraw.TextCentered(draw, origin, end, WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_TextDisabled), message);
            ImDrawList.PopClipRect(draw);
            ImGui.Dummy(size);
            return extra;
        }

        var timing = _timelineTiming!;
        double duration = _timelineDuration;
        bool ready = renderer is not null;
        RefreshSetSpeedSyncDocument();
        var manualMeters = _document.TimeSignatures;
        if (_beatClock is null || !ReferenceEquals(_timelineBeatMeters, manualMeters))
        {
            (_beatClock, _effectiveTimelineMeters) = BuildSyncedTimeline(timing, manualMeters);
            _timelineBeatMeters = manualMeters;
        }
        var clock = _beatClock;
        var meters = _effectiveTimelineMeters!;
        double position = renderer?.PlayTime ?? _chartTimeline.Playhead;
        double beat = Math.Max(0, clock.BeatAt(position));
        int selectedFloor = _timelineFloor;
        bool canSeek = ready && _playbackView != PlaybackView.Manual;

        EditorControls.Readout(Timeline.FormatPosition(position), accent: true);
        if ((uint)selectedFloor < (uint)timing.EntryTimes.Length)
            ToolbarReadout(L.F("TimelineFloorNumber", selectedFloor, timing.EntryTimes.Length - 1));
        var (measure, beatInMeasure) = meters.PositionAt(beat);
        ToolbarReadout(L.F("TimelineMeasure", measure, beatInMeasure));
        string meterLabel = L.T("TimeSignature") + "###edit-time-signature";
        ContinueToolbarGroup(ButtonWidth(meterLabel));
        bool canEditMeter = canSeek && renderer?.IsPlaying == false;
        if (!canEditMeter) ImGui.BeginDisabled(1);
        if (ImGui.Button(meterLabel, default) != 0)
        {
            _activeCanvasPane = CanvasPane.Main;
            double editBeat = meters.Snap(beat);
            if (clock.TimeAt(editBeat) > duration + 1e-7)
                editBeat = meters.Snap(beat, previousOnly: true);
            OpenTimeSignaturePopup(editBeat, meters);
        }
        WidgetDraw.ItemTooltip(L.T("TimeSignature"));
        if (!canEditMeter) ImGui.EndDisabled();
        ImGui.BeginDisabled((byte)(ready ? 0 : 1));
        DrawTimelineRangeControls(duration, editing, timing.EntryTimes, canSeek);
        ImGui.EndDisabled();
        FitCameraCurveHeight(contentBottom - ImGui.GetCursorScreenPos().y - TimelineRulerHeight - TimelineFloorHeight * trackCount);
        float extraHeight = AvailableTimelineHeight(trackCount, contentBottom);
        if (_chartTimeline.Waveform is not null)
        {
            _chartTimeline.WaveformHeight += extraHeight;
            _chartTimeline.RulerHeight += extraHeight;
        }
        else
            _chartTimeline.TrackHeight += extraHeight / Math.Max(1, trackCount);
        _chartTimeline.Playhead = position;
        PlaybackRange? previousRange = _chartTimeline.PlaybackRange;
        TimelineFloorDragContext? floorDrag = editing && canSeek && renderer?.IsPlaying == false && HasCurrentPlayback
            ? new(_document, _document.ChangeVersion, timing, duration, clock, meters) : null;
        bool moved = _chartTimeline.DrawChart("chart", duration, clock, meters, timing.EntryTimes, _timelineEventTracks, selectedFloor,
            _timelineRangeAnchor, editing, canSeek, renderer?.IsPlaying == true, _lastTimelinePosition, floorDrag, out int floor, out bool extend);
        if (ImGui.IsItemClicked((int)ImGuiMouseButton.ImGuiMouseButton_Left) != 0 ||
            ImGui.IsItemClicked((int)ImGuiMouseButton.ImGuiMouseButton_Right) != 0)
            _activeCanvasPane = CanvasPane.Main;
        if (_chartTimeline.CompletedFloorDrag is { } drop && _document.ApplyTimelineFloorRetime(drop.Retime, drop.Time))
            SelectFloor(drop.Retime.Floor, center: true);
        if (canEditMeter && _chartTimeline.PickedTimeSignatureBeat is double pickedBeat)
            OpenTimeSignaturePopup(pickedBeat, meters);
        if (renderer is not null)
        {
            if (moved)
            {
                SeekTimeline(renderer, _chartTimeline.Playhead, editing, floor, extend);
                if (editing) SyncSelectedFloorRange(timing.EntryTimes, duration);
            }
            if (_chartTimeline.RangeClearedBySeek)
                ClearTimelineRange();
            if (_loopingSelection is not null && _chartTimeline.PlaybackRange != previousRange)
                PauseToPreview();
            UpdateTimelineRangePreview(renderer, _chartTimeline.RangeDragTarget);
        }
        else
            EndTimelineRangePreview();
        _chartTimeline.DrawCameraCurveContext();
        HandleTimelineCameraCurveSelection(renderer, editing);
        if (!_chartTimeline.CameraCurveContextClick)
        {
            DrawTimelineRangeContext(ready, canEditMeter, timing.EntryTimes);
            if (ready) _modUi?.DrawContext(SharpFAI.ModApi.MenuSlot.TimelineContext, "###mod-timeline-context");
        }
        DrawTimelineEventSelection(renderer, editing);
        DrawTimeSignaturePopup(clock, meters, timing.SnapBpm, canEditMeter, timing.EntryTimes, selectedFloor);
        _lastTimelinePosition = _chartTimeline.Playhead;
        return extraHeight - (_chartTimeline.PreferredCameraCurveHeight - _chartTimeline.CameraCurveHeight);
    }

    private float AvailableTimelineHeight(int trackCount, float contentBottom) =>
        Math.Max(0, contentBottom - ImGui.GetCursorScreenPos().y - TimelineHeight(trackCount));

    private void UpdateTimelineSnapshot(LevelRenderer renderer, LevelRenderer.PlaybackTimeline timing, bool editing)
    {
        _timelineDuration = Math.Max(0, renderer.Duration);
        if (_timelineDocument != _document)
        {
            _chartTimeline.CloseCameraCurves();
            _timelineDocument = _document;
            _timelineTiming = null;
            _chartTimeline.PlaybackRange = null;
            _timelineSelectedFloors = null;
            _chartTimeline.ViewStart = 0;
            _chartTimeline.ViewLength = Math.Max(Timeline.MinimumViewLength, _timelineDuration);
            _lastTimelinePosition = double.NaN;
        }
        if (!ReferenceEquals(_timelineTiming, timing))
        {
            _timelineTiming = timing;
            _timelineSelectedFloors = null;
            _beatClock = null;
        }
        if (_chartTimeline.PlaybackRange is { } range)
            _chartTimeline.PlaybackRange = range.Limit(_timelineDuration);
        if (editing) SyncSelectedFloorRange(timing.EntryTimes, _timelineDuration);
        _timelineFloor = editing ? _hasFloorSelection && !_inspectDecoration ? _floor : -1 : renderer.CurrentIndex;
        _timelineRangeAnchor = editing && _timelineFloor >= 0 ? _rangeAnchor : null;
        UpdateTimelineEventTracks(timing, _timelineDuration);
    }

    private void SyncSelectedFloorRange(ReadOnlySpan<double> times, double duration)
    {
        var previousSelection = _timelineSelectedFloors;
        var selection = _hasFloorSelection && !_inspectDecoration && _rangeAnchor.HasValue
            ? FloorRange : ((int First, int Last)?)null;
        if (selection == _timelineSelectedFloors) return;
        _timelineSelectedFloors = selection;
        if (selection is { } tiles && (uint)tiles.Last < (uint)times.Length)
            _chartTimeline.PlaybackRange = RangeForTiles(times, tiles.First, tiles.Last, duration);
        else if (selection is null && previousSelection is not null)
        {
            // A range derived from the selected tiles must disappear with that
            // selection. Keep an explicit A–B range when there was no tile-range
            // selection to begin with.
            ClearTimelineRange();
        }
    }

    /// <summary>Clears the tile/decoration selection and its derived timeline range.</summary>
    private void CancelFloorSelection()
    {
        bool hadTileRange = _timelineSelectedFloors is not null;
        _hasFloorSelection = false;
        _inspectDecoration = false;
        _rangeAnchor = null;
        _decoration = null;
        _selectedDecorations.Clear();
        _timelineSelectedFloors = null;
        if (hadTileRange)
            ClearTimelineRange();
    }

    private static PlaybackRange RangeForTiles(ReadOnlySpan<double> times, int first, int last, double duration)
    {
        int next = TimelineFloorTimes.LowerBound(times, Math.BitIncrement(times[last]), last + 1);
        return new PlaybackRange(Math.Max(0, times[first]), next < times.Length ? times[next] : duration).Limit(duration);
    }

    private void UpdateTimelineRangePreview(LevelRenderer renderer, double? target)
    {
        if (target is not double time)
        {
            EndTimelineRangePreview();
            return;
        }
        if (_rangePreviewTime is null)
        {
            if (_playbackView == PlaybackView.Edit)
                SwitchPlaybackView(PlaybackView.Preview);
            else
                PauseToPreview();
            _playbackFloor = null;
            renderer.SetProgressScrubbing(true);
        }
        if (_rangePreviewTime != time)
        {
            _rangePreviewTime = time;
            renderer.Seek(time);
        }
    }

    private void EndTimelineRangePreview()
    {
        if (_rangePreviewTime is null) return;
        _rangePreviewTime = null;
        _playback?.SetProgressScrubbing(false);
    }

    private void DrawTimelineRangeContext(bool ready, bool canEdit, double[] times)
    {
        const string context = "##timeline-range-context";
        if (ready && _chartTimeline.HoveringPlaybackRange && ImGui.GetIO()->KeyShift == 0 &&
            ImGui.IsItemClicked((int)ImGuiMouseButton.ImGuiMouseButton_Right) != 0)
            ImGui.OpenPopup(context, 0);
        if (ImGui.BeginPopup(context, 0) == 0) return;
        if (!ready || _chartTimeline.PlaybackRange is not { IsValid: true } range)
            ImGui.CloseCurrentPopup();
        else
        {
            if (ImGui.MenuItem(L.T("TimelineExportRange")) != 0)
                OpenVideoRender(range);
            if (canEdit && !_pathLocked)
            {
                var tiles = TimelineFloorTimes.InRange(times, range.Start, range.End);
                if (_timelineSelectedFloors is { } selected && (uint)selected.Last < (uint)times.Length &&
                    RangeForTiles(times, selected.First, selected.Last, _timelineDuration) == range)
                    tiles = selected;
                DrawSpeedEnvelopeItem(_document, tiles);
                if (_showBranchCanvas && _branchEditor is { } branch && _branchLoadedVersion == branch.ChangeVersion &&
                    _branchPlayback is { IsLoading: false, LoadError: null, EditorTiming.EntryTimes: { Length: > 0 } entries } &&
                    ActiveBranch is { AnchorValid: true } track && (uint)track.AnchorFloor < (uint)times.Length)
                {
                    double offset = entries[0] - times[track.AnchorFloor] +
                        BranchPlaybackTiming.AlignOffset(entries, track.FirstHitAligned);
                    DrawSpeedEnvelopeItem(branch, TimelineFloorTimes.InRange(entries, range.Start + offset, range.End + offset));
                }
            }
        }
        ImGui.EndPopup();
    }

    private void ClearTimelineRange()
    {
        _chartTimeline.PlaybackRange = null;
        _timelineSelectedFloors = null;
        _rangeAnchor = null;
        if (_savedEditSelection is { } saved)
            _savedEditSelection = saved with { RangeAnchor = null };
        if (_loopingSelection is not null) PauseToPreview();
    }

    private void DrawTimelineRangeControls(double duration, bool editing, ReadOnlySpan<double> floorTimes, bool canSeek)
    {
        string loop = L.T(_loopingSelection is null ? "TimelineLoopRange" : "TimelineStopLoop");
        string export = L.T("TimelineExportRange");
        ContinueToolbar(ButtonWidth("A–B"));
        bool hasRange = _chartTimeline.PlaybackRange is { IsValid: true };
        if (hasRange) EditorControls.PushSelected();
        bool open = ImGui.Button("A–B", default) != 0;
        if (hasRange) ImGui.PopStyleColor();
        if (open)
            ImGui.OpenPopup("##timeline-range", 0);
        WidgetDraw.ItemTooltip(L.T("TimelineRangeHelp"));
        if (ImGui.BeginPopup("##timeline-range", 0) != 0)
        {
            ImGui.TextUnformatted(L.T("TimelineRangeHelp"));
            var (first, last) = FloorRange;
            bool canUseTiles = editing && _hasFloorSelection && !_inspectDecoration && (uint)last < (uint)floorTimes.Length;
            if (ImGui.MenuItem(L.T("TimelineRangeFromTiles"), null, 0, (byte)(canUseTiles ? 1 : 0)) != 0)
                _chartTimeline.PlaybackRange = RangeForTiles(floorTimes, first, last, duration);
            if (_chartTimeline.PlaybackRange is { IsValid: true } selected)
            {
                ImGui.TextUnformatted(RangeLabel(selected));
                if (ImGui.MenuItem(loop, null, 0, (byte)(canSeek ? 1 : 0)) != 0)
                    ToggleTimelineLoop(selected);
                if (ImGui.MenuItem(export) != 0)
                    OpenVideoRender(selected);
            }
            if (ImGui.MenuItem(L.T("TimelineClearRange"), null, 0,
                    (byte)(_chartTimeline.PlaybackRange is null ? 0 : 1)) != 0)
                ClearTimelineRange();
            ImGui.EndPopup();
        }

        if (_chartTimeline.PlaybackRange is not { IsValid: true } range)
            return;
        string span = RangeLabel(range);
        float spanWidth = EditorControls.ReadoutWidth(span);
        float right = ImGui.GetCursorScreenPos().x + ImGui.GetContentRegionAvail().x;
        if (ImGui.GetItemRectMax().x + spanWidth + ButtonWidth(loop) + ButtonWidth(export) +
            3 * ImGui.GetStyle()->ItemSpacing.x > right)
            return;
        ToolbarReadout(span);

        ContinueToolbar(ButtonWidth(loop));
        ImGui.BeginDisabled((byte)(canSeek ? 0 : 1));
        if (ImGui.Button(loop, default) != 0)
            ToggleTimelineLoop(range);
        ImGui.EndDisabled();
        ContinueToolbar(ButtonWidth(export));
        if (ImGui.Button(export, default) != 0)
            OpenVideoRender(range);
    }

    private static string RangeLabel(PlaybackRange range) =>
        $"{Timeline.FormatPosition(range.Start)} – {Timeline.FormatPosition(range.End)}";

    private void ToggleTimelineLoop(PlaybackRange range)
    {
        if (_loopingSelection is not null)
        {
            PauseToPreview();
            return;
        }
        SwitchPlaybackView(PlaybackView.Auto);
        if (_startPlayback)
        {
            _loopingSelection = range;
            _playbackFloor = null;
        }
    }

    private static bool IsSyncedTimelineBeat(EditorTimeSignatures meters, double beat)
    {
        var marker = meters.Changes[meters.IndexAt(beat)];
        return marker.Synced && Math.Abs(marker.Beat - beat) <= 1e-7;
    }

    private void OpenTimeSignaturePopup(double beat, EditorTimeSignatures meters)
    {
        _meterBeat = beat;
        var change = meters.Changes[meters.IndexAt(beat)];
        (_meterNumerator, _meterDenominator) = (change.Signature.Numerator, change.Signature.Denominator);
        _meterNumeratorDraft = null;
        _meterBpmDraft = change.Beat == beat
            ? change.TimelineBpm?.ToString(CultureInfo.InvariantCulture) ?? "" : "";
        ImGui.OpenPopup("##chart-time-signature", 0);
    }

    private void DrawTimeSignaturePopup(EditorBeatClock clock, EditorTimeSignatures meters, double levelBpm, bool canEdit,
        ReadOnlySpan<double> floorTimes, int selectedFloor)
    {
        if (ImGui.BeginPopup("##chart-time-signature", 0) == 0)
            return;
        if (!canEdit)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.TextUnformatted(L.T("TimeSignature"));
        WidgetDraw.TextDisabled(L.F("TimelineAtTime", Timeline.FormatPosition(Math.Max(0, clock.TimeAt(_meterBeat)))));
        if (IsSyncedTimelineBeat(meters, _meterBeat))
        {
            ImGui.TextWrapped(L.T("SetSpeedSyncedMeterHelp"));
            ImGui.EndPopup();
            return;
        }
        ImGui.SetNextItemWidth(100 * _uiScale);
        bool validNumerator = DrawIntegerExpression(L.T("TimelineNumerator"), ref _meterNumerator, ref _meterNumeratorDraft, 1, out _);
        ImGui.SetNextItemWidth(100 * _uiScale);
        if (ImGui.BeginCombo(L.T("TimelineDenominator"), _meterDenominator.ToString()) != 0)
        {
            for (int denominator = 1; denominator <= TimeSignature.MaxDenominator; denominator *= 2)
                if (ImGui.Selectable(denominator.ToString(), (byte)(denominator == _meterDenominator ? 1 : 0), 0, default) != 0)
                    _meterDenominator = denominator;
            ImGui.EndCombo();
        }

        TimeSignature signature = new(_meterNumerator, _meterDenominator);
        string bpmHint = L.F("TimelineLevelBpm", levelBpm);
        ImGui.SetNextItemWidth(Math.Max(100 * _uiScale, ImGui.CalcTextSize(bpmHint).x + 2 * ImGui.GetStyle()->FramePadding.x));
        if (EditText(L.T("TimelineBpm"), bpmHint, _meterBpmDraft, live: true) is { } draft)
            _meterBpmDraft = draft;
        bool usesLevelBpm = string.IsNullOrWhiteSpace(_meterBpmDraft);
        bool validBpm = EditorNumberExpression.TryEvaluate(_meterBpmDraft, out double enteredBpm) &&
            EditorTimeSignatures.IsValidBpm(enteredBpm);
        double? timelineBpm = usesLevelBpm ? null : enteredBpm;
        if (!usesLevelBpm && !validBpm) WidgetDraw.TextDisabled(L.T("TimelineBpmInvalid"));

        bool valid = validNumerator && signature.IsValid && (usesLevelBpm || validBpm);
        if (!valid) ImGui.BeginDisabled(1);
        if (ImGui.Button(L.T("TimelineApplyHere"), default) != 0)
        {
            _document.SetTimeSignature(_meterBeat, signature, timelineBpm);
            ImGui.CloseCurrentPopup();
        }
        if (_meterBeat > 0 && !IsSyncedTimelineBeat(meters, 0))
        {
            ImGui.SameLine();
            if (ImGui.Button(L.T("TimelineApplyAtStart"), default) != 0)
            {
                _document.SetTimeSignature(0, signature, timelineBpm);
                ImGui.CloseCurrentPopup();
            }
        }
        if (!valid) ImGui.EndDisabled();
        var existing = meters.Changes[meters.IndexAt(_meterBeat)];
        if (existing.Beat == _meterBeat &&
            (_meterBeat != 0 || existing.Signature != TimeSignature.Common || existing.TimelineBpm.HasValue))
        {
            ImGui.SameLine();
            if (ImGui.Button(L.T("TimelineRemoveSignature"), default) != 0)
            {
                _document.SetTimeSignature(_meterBeat, null);
                ImGui.CloseCurrentPopup();
            }
        }

        double? floorBeat = TimelineNavigation.TimeSignatureBeatAtFloor(floorTimes, selectedFloor, clock, meters);
        ImGui.BeginDisabled((byte)(valid && floorBeat is double beat && !IsSyncedTimelineBeat(meters, beat) ? 0 : 1));
        if (ImGui.Button(L.T("TimelineApplyAtFloor"), default) != 0 && floorBeat is double exactBeat)
        {
            _document.SetTimeSignature(exactBeat, signature, timelineBpm);
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        if (floorBeat.HasValue)
        {
            ImGui.SameLine();
            WidgetDraw.TextDisabled(L.F("TimelineFloorAtTime", selectedFloor, Timeline.FormatPosition(floorTimes[selectedFloor])));
        }
        else if (ImGui.IsItemHovered((int)ImGuiHoveredFlags.ImGuiHoveredFlags_AllowWhenDisabled) != 0)
            WidgetDraw.Tooltip(L.T("TimelineSelectFloorForSignature"));
        ImGui.EndPopup();
    }

    private void SeekTimeline(LevelRenderer renderer, double seconds, bool editing, int marker, bool extend = false)
    {
        if (!editing)
        {
            PauseToPreview();
            if (marker >= 0)
            {
                SelectFloor(marker, false);
                _playbackFloor = null;
                renderer.SelectFloor(marker);
            }
            else
                renderer.Seek(seconds);
            return;
        }

        var camera = (Position: renderer.Camera.Position, Zoom: renderer.Camera.Zoom);
        if (marker >= 0)
            renderer.SelectFloor(marker);
        else
            renderer.Seek(seconds);
        int floor = marker >= 0 ? marker : renderer.CurrentIndex;
        if (marker >= 0 || _floor != floor || !_hasFloorSelection || _inspectDecoration)
        {
            SelectFloorFromView(floor, extend);
            _playbackFloor = null;
            if (renderer.TryGetFloorCenter(_floor, out Vector2 center))
                camera.Position = center;
        }
        RestoreEditCamera(renderer, camera);
    }
}
