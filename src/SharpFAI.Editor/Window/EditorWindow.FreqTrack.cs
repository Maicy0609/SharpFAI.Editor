using System.Globalization;
using ImGui4NET;
using SharpFAI.Player;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.FreqTrack;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private enum FreqTrackMode { Fixed, Glide, Noise }

    private bool _showFreqTrack;
    private FreqTrackMode _freqTrackMode;
    private int _freqStartTone = 48;
    private int _freqEndTone = 48;
    private float _freqStartHz = 261.626f;
    private float _freqEndHz = 261.626f;
    private bool _freqOuterLoop;
    private bool _freqBeatsMode;
    private float _freqCountOrBeats = 32;
    private int _freqMarkerEveryTiles;
    private int _freqEase;
    private string? _freqTrackStatus;

    private void DrawFreqTrack()
    {
        if (!_showFreqTrack)
            return;
        ImGui.SetNextWindowSize(WidgetDraw.V2(480, 540), (int)ImGuiCond.ImGuiCond_FirstUseEver);
        using var theme = WindowThemeRuntime.Push(FreqTrackWindow);
        if (ImGui.Begin(FreqTrackWindow, ref _showFreqTrack) == 0)
        {
            ImGui.End();
            return;
        }

        WindowThemeRuntime.DrawBackground();
        EditorDocument document = ActiveFrequencyDocument;
        int floor = ActiveFrequencyFloor;
        bool selected = ActiveFrequencySelection;
        string target = BranchEditTarget is not null
            ? ActiveBranch?.Name ?? (L.IsChinese ? "分轨" : "Branch")
            : L.IsChinese ? "主轨" : "Main track";
        WidgetDraw.TextDisabled(string.Create(CultureInfo.InvariantCulture, $"{target} · F{floor}"));

        if (_playbackView != PlaybackView.Edit)
        {
            ImGui.TextWrapped(L.IsChinese
                ? "返回编辑模式后才能使用辅助铺设工具。"
                : "Return to edit mode before using Frequency Track.");
            ImGui.End();
            return;
        }

        bool mainFloorZero = !document.IsBranchDocument && floor == 0 &&
            !BranchEventRules.AllowsFirstFloorEvent(false, false, "SetSpeed");
        if (!selected || mainFloorZero)
        {
            ImGui.TextWrapped(mainFloorZero
                ? L.IsChinese
                    ? "主轨第 0 格不能放置 SetSpeed；请选择其他砖块。"
                    : "The main track cannot place SetSpeed on floor 0. Select another tile."
                : L.IsChinese
                    ? "请在当前编辑画布中单选一个砖块。"
                    : "Select one tile in the active editing canvas.");
        }

        ImGui.SeparatorText(L.IsChinese ? "音调" : "Tone");
        DrawTonePicker(L.IsChinese ? "起始音" : "Start tone", "##freq-start-tone",
            ref _freqStartTone, ref _freqStartHz);
        DrawFrequencyInput(L.IsChinese ? "起始频率 (Hz)" : "Start frequency (Hz)", "##freq-start-hz",
            ref _freqStartHz);
        if (_freqTrackMode == FreqTrackMode.Glide)
        {
            DrawTonePicker(L.IsChinese ? "终点音" : "End tone", "##freq-end-tone",
                ref _freqEndTone, ref _freqEndHz);
            DrawFrequencyInput(L.IsChinese ? "终点频率 (Hz)" : "End frequency (Hz)", "##freq-end-hz",
                ref _freqEndHz);
        }

        ImGui.SeparatorText(L.IsChinese ? "生成" : "Generate");
        DrawFieldLabel(L.IsChinese ? "模式" : "Mode");
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##freq-mode",
                FrequencyModeName(_freqTrackMode), (int)ImGuiComboFlags.ImGuiComboFlags_HeightSmall) != 0)
        {
            foreach (FreqTrackMode mode in Enum.GetValues<FreqTrackMode>())
            {
                if (ImGui.Selectable(FrequencyModeName(mode) + "###freq-mode-" + (int)mode,
                        (byte)(mode == _freqTrackMode ? 1 : 0), 0, default) != 0)
                    _freqTrackMode = mode;
            }
            ImGui.EndCombo();
        }
        ImGui.Checkbox(L.IsChinese ? "外圈" : "Outer loop", ref _freqOuterLoop);
        ImGui.SameLine();
        ImGui.Checkbox(L.IsChinese ? "按拍数计算" : "Calculate by beats", ref _freqBeatsMode);
        DrawFieldLabel(_freqBeatsMode
            ? L.IsChinese ? "目标拍数" : "Target beats"
            : L.IsChinese ? "砖块数量" : "Tile count");
        ImGui.SetNextItemWidth(-1);
        if (ImGui.DragFloat("##freq-count-or-beats",
                ref _freqCountOrBeats, _freqBeatsMode ? .1f : .25f,
                _freqBeatsMode ? .5f : 1, 100_000, _freqBeatsMode ? "%.2f" : "%.0f") != 0)
        {
            _freqCountOrBeats = Math.Clamp(_freqCountOrBeats,
                _freqBeatsMode ? .5f : 1, 100_000);
        }
        if (_freqTrackMode != FreqTrackMode.Glide)
        {
            DrawFieldLabel(L.IsChinese ? "标记间隔 (0 = 关闭)" : "Marker interval (0 = off)");
            ImGui.SetNextItemWidth(-1);
            if (ImGui.DragInt("##freq-marker-interval", ref _freqMarkerEveryTiles, .1f, 0, 1000) != 0)
                _freqMarkerEveryTiles = Math.Max(0, _freqMarkerEveryTiles);
        }
        if (_freqTrackMode == FreqTrackMode.Glide)
        {
            DrawFieldLabel(L.IsChinese ? "缓动" : "Ease");
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##freq-ease", FreqTrackLogic.EaseNames[_freqEase]) != 0)
            {
                for (int i = 0; i < FreqTrackLogic.EaseNames.Length; i++)
                {
                    if (ImGui.Selectable(FreqTrackLogic.EaseNames[i] + "###freq-ease-" + i,
                            (byte)(i == _freqEase ? 1 : 0), 0, default) != 0)
                        _freqEase = i;
                }
                ImGui.EndCombo();
            }
        }

        if (TryBuildFrequencyTrack(document, floor, out FrequencyTrackPlan? plan, out string? error) &&
            plan is { } preview)
        {
            ImGui.TextWrapped(string.Create(CultureInfo.InvariantCulture,
                $"F{floor} · {preview.Angles.Count} tiles · {preview.Bpm:0.###} BPM · {preview.CurrentBpm:0.###} BPM"));
        }
        else
        {
            ImGui.TextWrapped(error);
        }

        ImGui.BeginDisabled((byte)(plan is not null && selected && !mainFloorZero ? 0 : 1));
        if (ImGui.Button(L.IsChinese ? "生成到当前砖块之后" : "Generate after selected tile",
                WidgetDraw.V2(-1, 0)) != 0 && plan is not null)
        {
            if (document.InsertFrequencyTrack(floor, [.. plan.Angles], plan.Bpm, plan.CorrectionBpm))
            {
                WithActiveTrack(() =>
                {
                    SelectFloor(floor, true);
                    _eventType = "SetSpeed";
                    _eventPage = 0;
                });
                _freqTrackStatus = L.IsChinese
                    ? string.Create(CultureInfo.InvariantCulture,
                        $"已生成 {plan.Angles.Count} 个角度；已定位到 F{floor} 的 SetSpeed 事件。")
                    : string.Create(CultureInfo.InvariantCulture,
                        $"Generated {plan.Angles.Count} angles and selected the SetSpeed event on F{floor}.");
            }
            else
            {
                _freqTrackStatus = L.IsChinese
                    ? "无法写入当前砖块；请检查选择位置和谱面数据。"
                    : "Could not write to the selected tile. Check the selection and chart data.";
            }
        }
        ImGui.EndDisabled();
        if (_freqTrackStatus is not null)
        {
            ImGui.Spacing();
            ImGui.TextWrapped(_freqTrackStatus);
        }
        if (plan?.Markers.Count > 0)
        {
            string markerText = L.IsChinese
                ? $"节拍标记：{plan.Markers.Count} 个"
                : $"Beat markers: {plan.Markers.Count}";
            WidgetDraw.TextDisabled(markerText);
        }
        ImGui.End();
    }

    private EditorDocument ActiveFrequencyDocument => BranchEditTarget ?? _branchMain ?? _document;

    private int ActiveFrequencyFloor =>
        BranchEditTarget is not null ? _branchFloor : _floor;

    private bool ActiveFrequencySelection =>
        BranchEditTarget is not null
            ? _branchHasFloorSelection
            : _hasFloorSelection && !_inspectDecoration && _rangeAnchor is null;

    private void DrawTonePicker(string label, string id, ref int index, ref float hertz)
    {
        index = Math.Clamp(index, 0, FrequencyTone.All.Count - 1);
        DrawFieldLabel(label);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo(id, FrequencyTone.All[index].Label) != 0)
        {
            for (int i = 0; i < FrequencyTone.All.Count; i++)
            {
                FrequencyTone tone = FrequencyTone.All[i];
                if (ImGui.Selectable(tone.Label + "###" + id + "-" + i,
                        (byte)(i == index ? 1 : 0), 0, default) == 0) continue;
                index = i;
                hertz = (float)tone.Hertz;
            }
            ImGui.EndCombo();
        }
    }

    private static void DrawFrequencyInput(string label, string id, ref float hertz)
    {
        DrawFieldLabel(label);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.DragFloat(id, ref hertz, .01f, .001f, 30_000, "%.3f",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            hertz = Math.Clamp(hertz, .001f, 30_000);
    }

    private static void DrawFieldLabel(string label) => ImGui.TextUnformatted(label);

    private string FrequencyModeName(FreqTrackMode mode) => mode switch
    {
        FreqTrackMode.Fixed => L.IsChinese ? "固定频率" : "Fixed frequency",
        FreqTrackMode.Glide => L.IsChinese ? "频率滑音" : "Frequency glide",
        FreqTrackMode.Noise => L.IsChinese ? "随机噪声" : "Random noise",
        _ => mode.ToString()
    };

    private bool TryBuildFrequencyTrack(EditorDocument document, int floor,
        out FrequencyTrackPlan? plan, out string? error)
    {
        plan = null;
        error = null;
        double startHz = _freqStartHz;
        double endHz = _freqEndHz;
        if (!double.IsFinite(startHz) || startHz <= 0 ||
            _freqTrackMode == FreqTrackMode.Glide && (!double.IsFinite(endHz) || endHz <= 0))
        {
            error = L.IsChinese ? "起始和终点频率必须大于 0。" : "Start and end frequencies must be greater than 0.";
            return false;
        }
        if (!document.CanInsertTiles(floor, [NormalizeAngle(document.OutgoingAngle(floor) + 1)]))
        {
            error = L.IsChinese ? "当前砖块之后不能插入角度。" : "Angles cannot be inserted after the selected tile.";
            return false;
        }

        double currentBpm = document.BpmAt(floor);
        if (!double.IsFinite(currentBpm) || currentBpm <= 0)
        {
            error = L.IsChinese ? "当前砖块的有效 BPM 无效。" : "The selected tile has an invalid effective BPM.";
            return false;
        }
        double direction = NormalizeAngle(document.OutgoingAngle(floor));
        double bpmPerSecond = currentBpm / 60;
        double octave = Math.Pow(2, Math.Floor(Math.Log(_freqTrackMode == FreqTrackMode.Glide
            ? Math.Min(startHz, endHz) / bpmPerSecond
            : startHz / bpmPerSecond, 2)));
        IReadOnlyList<double> angles;
        IReadOnlyList<FreqTrackMarker> markers = [];
        double bpm;
        double? correction = null;

        if (_freqTrackMode == FreqTrackMode.Glide)
        {
            double targetBeats = _freqBeatsMode ? Math.Max(_freqCountOrBeats, .05) : 0;
            int targetCount = _freqBeatsMode ? 0 : Math.Clamp((int)Math.Round(_freqCountOrBeats), 1, 100_000);
            FreqTrackGlideResult glide = FreqTrackLogic.AddSegmentsAsFloorGlide(
                startHz, endHz, 1_000_000_000, bpmPerSecond, octave, _freqOuterLoop, direction,
                0, targetBeats, targetCount, _freqEase, 0, double.NaN);
            angles = glide.Angles;
            markers = glide.Markers;
            bpm = currentBpm * octave * (_freqOuterLoop ? 2 : 1);
            if (Math.Abs(glide.LastTileBpmScale - 1) > .001)
                correction = bpm * glide.LastTileBpmScale;
        }
        else
        {
            double segmentAngle = _freqOuterLoop
                ? 180 - 360 * bpmPerSecond * octave / startHz
                : 180 - 180 * bpmPerSecond * octave / startHz;
            double tileBeats = FreqTrackLogic.TileBeats(0, segmentAngle);
            if (tileBeats <= 1e-5)
            {
                error = L.IsChinese
                    ? "此频率生成了 180° 直线砖；请调整频率或外圈设置。"
                    : "This frequency produces a 180° straight tile. Adjust the frequency or outer-loop setting.";
                return false;
            }
            int count = _freqBeatsMode
                ? Math.Max(2, (int)Math.Round(Math.Max(_freqCountOrBeats, .5) / tileBeats) + 1)
                : Math.Max(1, (int)Math.Round(_freqCountOrBeats));
            count = Math.Clamp(count, 1, 100_000);
            angles = _freqTrackMode == FreqTrackMode.Noise
                ? FreqTrackLogic.GenerateNoiseSegment(segmentAngle, count, direction)
                : FreqTrackLogic.AddSegmentsAsFloor(segmentAngle, count, direction, _freqMarkerEveryTiles);
            bpm = startHz * 60 * tileBeats;
        }

        if (angles.Count == 0)
        {
            error = L.IsChinese ? "当前参数没有生成任何砖块。" : "The current settings did not generate any tiles.";
            return false;
        }
        if (angles.Any(angle => !double.IsFinite(angle)) || !double.IsFinite(bpm) || bpm <= 0)
        {
            error = L.IsChinese ? "生成结果包含无效数值。" : "The generated result contains invalid numbers.";
            return false;
        }
        plan = new([.. angles], markers, bpm, correction, currentBpm);
        return true;
    }

    private static double NormalizeAngle(double angle) => (angle % 360 + 360) % 360;

    private sealed record FrequencyTrackPlan(IReadOnlyList<double> Angles,
        IReadOnlyList<FreqTrackMarker> Markers, double Bpm, double? CorrectionBpm, double CurrentBpm);
}
