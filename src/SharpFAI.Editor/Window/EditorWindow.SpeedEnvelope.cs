using ImGui4NET;
using SharpFAI.Player;
using OpenTK.Mathematics;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.FreqTrack;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Engine;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private EditorDocument? _speedDocument;
    private SpeedCurve? _speedCurve;
    private int _speedVersion;
    private bool _openSpeedEnvelope;
    private int _speedDrag = -1;
    private int _speedBendDrag = -1;
    private float _speedGraphMax;
    private string? _speedError;

    private void DrawCanvasSpeedContext(EditorDocument document, (int First, int Last) range,
        LevelRenderer renderer, Vector2 cursor)
    {
        if (_playbackView != PlaybackView.Edit || _startPlayback || _playback?.IsPlaying == true ||
            renderer.IsPlaying || _pathLocked || range.First >= range.Last) return;

        string popup = document.IsBranchDocument ? "##branch-speed-context" : "##main-speed-context";
        if (ImGui.GetIO()->KeyShift == 0 && ImGui.IsItemClicked((int)ImGuiMouseButton.ImGuiMouseButton_Right) != 0)
        {
            int hit = renderer.PickFloor(cursor);
            if (hit >= range.First && hit <= range.Last) ImGui.OpenPopup(popup);
        }
        if (ImGui.BeginPopup(popup) == 0) return;
        DrawSpeedEnvelopeItem(document, range);
        ImGui.EndPopup();
    }

    private void DrawSpeedEnvelopeItem(EditorDocument document, (int First, int Last) range)
    {
        bool branch = document.IsBranchDocument;
        bool enough = range.First < range.Last && range.Last <= document.LastFloor;
        if (branch && !enough) return;
        bool valid = enough && range.First >= (branch ? 0 : 1);
        bool conflict = valid && document.HasSpeedCurveConflict(range.First, range.Last);
        string label = L.IsChinese ? "添加 / 编辑变速包络…" : "Add / edit speed envelope…";
        if (branch) label = (L.IsChinese ? "分轨：" : "Branch: ") + label;
        if (ImGui.MenuItem(label, null, 0, (byte)(valid && !conflict ? 1 : 0)) != 0)
        {
            if (_playbackView != PlaybackView.Edit) SwitchPlaybackView(PlaybackView.Edit);
            _speedDocument = document;
            _speedVersion = document.ChangeVersion;
            _speedCurve = document.FindSpeedCurve(range.First, range.Last) ?? new(range.First, range.Last,
                [new(0, document.BpmAt(range.First)), new(1, document.BpmAt(range.Last))]);
            _speedGraphMax = (float)_speedCurve.Points.Max(p => p.Bpm) * 1.25f;
            _speedDrag = _speedBendDrag = -1;
            _speedError = null;
            _openSpeedEnvelope = true;
        }
        if (!enough) ImGui.TextUnformatted(L.IsChinese ? "A–B 需包含至少两块砖。" : "Include at least two tiles in A–B.");
        else if (!valid) ImGui.TextUnformatted(L.IsChinese ? "主轨选区请从第 1 块砖开始。" : "Start the main-track selection at tile 1 or later.");
        else if (conflict) ImGui.TextUnformatted(L.IsChinese ? "选区已有变速事件，请先清除。" : "Clear existing speed events in this selection first.");
    }

    private void DrawSpeedEnvelope()
    {
        const string popup = "###speed-envelope";
        if (_openSpeedEnvelope)
        {
            ImGui.OpenPopup(popup);
            _openSpeedEnvelope = false;
        }
        ImGui.SetNextWindowSize(WidgetDraw.V2(700 * _uiScale, 0), (int)ImGuiCond.ImGuiCond_Appearing);
        bool open = true;
        string title = (L.IsChinese ? "变速包络" : "Speed envelope") + popup;
        using var theme = WindowThemeRuntime.Push(title);
        if (ImGui.BeginPopupModal(title, ref open,
                (int)ImGuiWindowFlags.ImGuiWindowFlags_AlwaysAutoResize) == 0) return;
        if (_speedDocument is not { } document || _speedCurve is not { } curve)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        WindowThemeRuntime.DrawBackground();
        var points = curve.Points;
        ImGui.TextUnformatted($"F{curve.First} → F{curve.Last}");
        string ModeName(SpeedCurveMode mode) => mode switch
        {
            SpeedCurveMode.Beats => L.IsChinese ? "每 N 拍" : "Every N beats",
            SpeedCurveMode.Tiles => L.IsChinese ? "逐砖块（线性）" : "Each tile (linear)",
            _ => L.IsChinese ? "每毫秒" : "Every millisecond"
        };
        ImGui.SetNextItemWidth(230 * _uiScale);
        if (ImGui.BeginCombo(L.IsChinese ? "变动方式" : "Change interval", ModeName(curve.Mode)) != 0)
        {
            foreach (var mode in Enum.GetValues<SpeedCurveMode>())
                if (ImGui.Selectable(ModeName(mode), (byte)(curve.Mode == mode ? 1 : 0), 0, default) != 0)
                    _speedCurve = curve = curve with { Mode = mode };
            ImGui.EndCombo();
        }
        if (curve.Mode == SpeedCurveMode.Beats)
        {
            float step = (float)curve.BeatStep;
            ImGui.SetNextItemWidth(170 * _uiScale);
            if (ImGui.DragFloat(L.IsChinese ? "间隔拍数" : "Beat interval", ref step, .05f, .001f, 1000000, "%.3f",
                    (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
                _speedCurve = curve = curve with { BeatStep = step };
        }
        if (curve.Mode == SpeedCurveMode.Tiles)
        {
            ImGui.SetNextItemWidth(230 * _uiScale);
            if (ImGui.BeginCombo(L.IsChinese ? "变动缓速" : "Easing", FreqTrackLogic.EaseNames[curve.Ease]) != 0)
            {
                for (int i = 0; i < FreqTrackLogic.EaseNames.Length; i++)
                    if (ImGui.Selectable(FreqTrackLogic.EaseNames[i], (byte)(curve.Ease == i ? 1 : 0), 0, default) != 0)
                        _speedCurve = curve = curve with { Ease = i };
                ImGui.EndCombo();
            }
        }
        float start = (float)points[0].Bpm, finish = (float)points[^1].Bpm;
        ImGui.SetNextItemWidth(170 * _uiScale);
        if (ImGui.DragFloat(L.IsChinese ? "起始 BPM" : "Start BPM", ref start, 1, .001f, 1000000, "%.3f",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            points[0] = points[0] with { Bpm = start };
        ImGui.SameLine();
        ImGui.SetNextItemWidth(170 * _uiScale);
        if (ImGui.DragFloat(L.IsChinese ? "最终 BPM" : "End BPM", ref finish, 1, .001f, 1000000, "%.3f",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            points[^1] = points[^1] with { Bpm = finish };
        ImGui.SetNextItemWidth(170 * _uiScale);
        ImGui.DragFloat(L.IsChinese ? "纵轴上限" : "BPM axis maximum", ref _speedGraphMax, 1, 1, 1000000, "%.1f",
            (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp);
        DrawSpeedGraph(curve);
        ImGui.TextWrapped(L.IsChinese
            ? "拖动线条加点并调整 BPM；拖动线段中点手柄调整弯曲程度；右键删除中间控制点。"
            : "Drag the line to add a point and adjust BPM. Drag a segment handle to bend it. Right-click an interior point to delete it.");
        ImGui.TextWrapped(L.IsChinese
            ? $"最终 BPM 从 F{curve.Last} 生效。再次选中此区域可编辑包络。"
            : $"The final BPM takes effect at F{curve.Last}. Select this range again to edit the envelope.");
        bool stale = document.ChangeVersion != _speedVersion ||
            !ReferenceEquals(document, _document) && !ReferenceEquals(document, _branchEditor);
        if (stale) ImGui.TextWrapped(L.IsChinese ? "轨道已改变，请关闭并重新选择区域。" : "The track changed. Close and select the range again.");
        if (_speedError is not null) ImGui.TextWrapped(_speedError);
        ImGui.BeginDisabled((byte)(stale ? 1 : 0));
        if (ImGui.Button(L.IsChinese ? "应用包络" : "Apply envelope", default) != 0)
        {
            try
            {
                document.ApplySpeedCurve(curve);
                ImGui.CloseCurrentPopup();
            }
            catch (Exception error) { _speedError = error.Message; }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(L.IsChinese ? "取消" : "Cancel", default) != 0) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawSpeedGraph(SpeedCurve curve)
    {
        var points = curve.Points;
        ImVec2 origin = ImGui.GetCursorScreenPos();
        float width = 660 * _uiScale, height = 280 * _uiScale;
        float max = Math.Max(1, _speedGraphMax);
        ImGui.InvisibleButton("##speed-graph", WidgetDraw.V2(width, height));
        bool hovered = ImGui.IsItemHovered() != 0;
        var io = ImGui.GetIO();
        ImVec2 mouse = io->MousePos;
        var draw = ImGui.GetWindowDrawList();
        uint accent = WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_CheckMark);
        uint grid = WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_Border);
        ImVec2 Position(double t, double bpm) => WidgetDraw.V2(origin.x + (float)t * width,
            origin.y + height - (float)(bpm / max) * height);
        bool Near(ImVec2 p) => Math.Abs(p.x - mouse.x) < 9 * _uiScale && Math.Abs(p.y - mouse.y) < 9 * _uiScale;
        ImDrawList.PushClipRect(draw, origin, WidgetDraw.V2(origin.x + width, origin.y + height), 1);
        ImDrawList.AddRectFilled(draw, origin, WidgetDraw.V2(origin.x + width, origin.y + height),
            WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_FrameBg));
        for (int i = 0; i <= 4; i++)
        {
            float y = origin.y + height * i / 4;
            ImDrawList.AddLine(draw, WidgetDraw.V2(origin.x, y), WidgetDraw.V2(origin.x + width, y), grid);
            ImDrawList.AddText(draw, WidgetDraw.V2(origin.x + 4, y + 2), grid, $"{max * (4 - i) / 4:0.##}");
        }
        int hit = -1, bendHit = -1;
        bool lineHit = false;
        for (int i = 0; i < points.Count - 1; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            var previous = Position(a.Time, a.Bpm);
            for (int sample = 1; sample <= 64; sample++)
            {
                double t = sample / 64.0;
                double x = a.Time + (b.Time - a.Time) * t;
                var p = Position(x, curve.Evaluate(x));
                ImDrawList.AddLine(draw, previous, p, accent, 2 * _uiScale);
                previous = p;
            }
            var handle = Position((a.Time + b.Time) / 2, curve.Evaluate((a.Time + b.Time) / 2));
            ImDrawList.AddCircle(draw, handle, 4 * _uiScale, accent, 12, 1.5f * _uiScale);
            if (Near(handle) && Math.Abs(a.Bpm - b.Bpm) > .001) bendHit = i;
            double local = (mouse.x - origin.x - a.Time * width) / ((b.Time - a.Time) * width);
            if (local >= 0 && local <= 1 && Math.Abs(Position(0, curve.Evaluate(a.Time + (b.Time - a.Time) * local)).y - mouse.y) < 10 * _uiScale)
                lineHit = true;
        }
        for (int i = 0; i < points.Count; i++)
        {
            var p = Position(points[i].Time, points[i].Bpm);
            ImDrawList.AddCircleFilled(draw, p, 5 * _uiScale, accent);
            if (Near(p)) hit = i;
        }
        ImDrawList.PopClipRect(draw);
        double time = Math.Clamp((mouse.x - origin.x) / width, 0, 1);
        double bpm = Math.Clamp((origin.y + height - mouse.y) / height * max, .001, 1000000);
        if (hovered && hit > 0 && hit < points.Count - 1 && ImGui.IsMouseClicked(1, 0) != 0)
        {
            points.RemoveAt(hit);
            _speedDrag = _speedBendDrag = -1;
        }
        if (hovered && ImGui.IsMouseClicked(0, 0) != 0)
        {
            _speedDrag = hit;
            _speedBendDrag = hit < 0 ? bendHit : -1;
            if (hit < 0 && bendHit < 0 && lineHit && time > 0 && time < 1)
            {
                int index = points.FindIndex(p => p.Time >= time);
                if (time - points[index - 1].Time > .00001 && points[index].Time - time > .00001)
                {
                    points.Insert(index, new(time, bpm));
                    _speedDrag = index;
                }
            }
        }
        if (ImGui.IsMouseDown(0) == 0) _speedDrag = _speedBendDrag = -1;
        if (_speedDrag >= 0)
        {
            int index = _speedDrag;
            double x = index == 0 || index == points.Count - 1 ? points[index].Time
                : Math.Clamp(time, points[index - 1].Time + .000001, points[index + 1].Time - .000001);
            points[index] = points[index] with { Time = x, Bpm = bpm };
        }
        if (_speedBendDrag >= 0)
        {
            var a = points[_speedBendDrag];
            var b = points[_speedBendDrag + 1];
            double bend = Math.Clamp((bpm - (a.Bpm + b.Bpm) / 2) * 4 / (b.Bpm - a.Bpm), -1, 1);
            points[_speedBendDrag] = a with { Bend = bend };
        }
        if (hovered) ImGui.SetTooltip($"{time * 100:0.00}% · {bpm:0.###} BPM");
    }
}
