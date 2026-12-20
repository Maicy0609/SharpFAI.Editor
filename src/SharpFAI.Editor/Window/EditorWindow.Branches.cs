using System.Globalization;
using ImGui4NET;
using SharpFAI.Player;
using Newtonsoft.Json.Linq;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Inspector;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private EditorDocument? _branchMain;
    private EditorDocument? _branchEditor;
    private string? _activeBranchId;
    private string? _renameBranchId;
    private string? _deleteBranchId;
    private string _branchAnchorDraft = "";
    private readonly object _branchHitsoundEditGroup = new();
    private readonly Dictionary<string, object> _branchPresentationEditGroups = [];

    private BranchTrack? ActiveBranch =>
        ((_branchMain ?? _document).FindBranch(_activeBranchId ?? ""));

    private EditorDocument.BranchDraft? GetBranchDraft(EditorDocument main) =>
        _branchMain == main && _branchEditor is { Modified: true } editor && _activeBranchId is { } id &&
        main.FindBranch(id) is not null ? new(id, editor) : null;

    private bool CanCreateBranch() =>
        _playbackView == PlaybackView.Edit && !_inspectDecoration &&
        _hasFloorSelection && _rangeAnchor is null && _floor > 0 &&
        _floor <= _document.LastFloor;

    private void CreateBranchFromSelection()
    {
        if (!CanCreateBranch())
        {
            _showBranches = true;
            return;
        }

        _document.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create(Guid.NewGuid().ToString("N"),
            _document.NextBranchName(L.IsChinese ? "分轨 " : "Branch "),
            _floor, (JObject)_document.SnapshotForPlayback().root);
        _document.AddBranch(branch);
        _showBranches = true;
        OpenBranch(branch.Id);
    }

    private void OpenBranch(string id)
    {
        if (_activeBranchId == id && _branchEditor is not null)
        {
            _focusBranchCanvas = _showBranchCanvas = true;
            return;
        }
        EditorDocument main = _branchMain ?? _document;
        if (_branchMain is not null && !CommitActiveBranch())
            return;
        main = _branchMain ?? main;
        BranchTrack? branch = main.FindBranch(id);
        if (branch is null)
            return;
        if (!branch.AnchorValid)
        {
            ShowError(new InvalidOperationException(L.IsChinese
                ? "该分轨的锚点已失效，请先重新绑定锚点。"
                : "This branch anchor is invalid. Rebind it before editing."));
            return;
        }

        EditorDocument? previous = _branchEditor;
        var editor = EditorDocument.CreateBranchDocument(main.PlaybackPath, branch.Source);
        _branchMain = main;
        _branchEditor = editor;
        _activeBranchId = id;
        _activeCanvasPane = CanvasPane.Branch;
        _branchLoadedVersion = -1;
        _branchFloor = 0;
        _branchHasFloorSelection = true;
        _branchRangeAnchor = null;
        _branchEventType = null;
        _branchEventPage = 0;
        _showBranches = true;
        _focusBranchCanvas = _showBranchCanvas = true;
        if (previous is not null)
            DisposeBranchPlayback();
    }

    private bool CommitActiveBranch()
    {
        if (_branchMain is null || _branchEditor is null || _activeBranchId is null)
            return true;
        if (!_branchEditor.Modified)
            return true;
        JObject source = (JObject)_branchEditor.SnapshotForPlayback().root;
        if (!_branchMain.CommitBranchSource(_activeBranchId, source))
            return false;
        _branchEditor.MarkSaved();
        return true;
    }

    private bool ReturnToMainTrack()
    {
        if (!CommitActiveBranch())
            return false;
        _focusBranchCanvas = false;
        _activeCanvasPane = CanvasPane.Main;
        ImGui.SetWindowFocus(_glassPreferences.WindowedCanvas
            ? _glassPreferences.CanvasMaximized ? MaximizedCanvasWindow : WindowedCanvasWindow
            : CanvasWindow);
        return true;
    }

    private void ClearBranchSession()
    {
        DisposeBranchPlayback();
        _branchMain = null;
        _branchEditor = null;
        _activeBranchId = null;
        _activeCanvasPane = CanvasPane.Main;
        _renameBranchId = null;
        _deleteBranchId = null;
        _branchFileStatus = null;
        _showBranchCanvas = false;
        _focusBranchCanvas = false;
    }

    private void CloseBranchSession()
    {
        if (!CommitActiveBranch())
            return;
        ClearBranchSession();
    }

    private void DeleteBranch(string id)
    {
        EditorDocument main = _branchMain ?? _document;
        if (_activeBranchId == id)
        {
            if (!CommitActiveBranch())
                return;
            ClearBranchSession();
        }
        main.RemoveBranch(id);
        if (_renameBranchId == id)
            _renameBranchId = null;
        if (_deleteBranchId == id)
            _deleteBranchId = null;
    }

    private void DrawBranches()
    {
        if (!_showBranches)
            return;
        var bounds = GlassBounds;
        var origin = ImGui.GetMainViewport()->Pos;
        float width = Math.Min(520 * _uiScale, bounds.ContentWidth);
        var previous = ImGui.FindWindowByName(BranchWindow);
        // Older sessions could save this child-only panel at ImGui's 32 px minimum.
        var placement = previous != null && previous->DockId == 0 && previous->Size.x < 100 * _uiScale
            ? ImGuiCond.ImGuiCond_Always : ImGuiCond.ImGuiCond_FirstUseEver;
        ImGui.SetNextWindowSize(WidgetDraw.V2(width, Math.Min(620 * _uiScale, bounds.ContentHeight)),
            (int)placement);
        ImGui.SetNextWindowPos(WidgetDraw.V2(origin.x + bounds.Width - bounds.Margin - width,
            origin.y + bounds.ContentTop), (int)placement, default);
        using var theme = WindowThemeRuntime.Push(BranchWindow);
        if (!BeginFramedSidePanel(BranchWindow, ref _showBranches))
            return;

        EditorDocument main = _branchMain ?? _document;
        if (_branchMain is not null)
        {
            WidgetDraw.TextDisabled(L.IsChinese
                ? "主轨和分轨同时显示；点击画布切换键盘编辑目标。"
                : "Main and branch are shown together. Click a canvas to choose the keyboard target.");
            if (ImGui.Button(L.IsChinese ? "关闭分轨视图" : "Close branch view", default) != 0)
                CloseBranchSession();
            ImGui.SameLine();
            ImGui.BeginDisabled((byte)(CanCreateBranch() ? 0 : 1));
            if (ImGui.Button(L.IsChinese ? "从主轨选区新建" : "New from main selection", default) != 0)
                CreateBranchFromSelection();
            ImGui.EndDisabled();
        }
        else
        {
            ImGui.BeginDisabled((byte)(CanCreateBranch() ? 0 : 1));
            if (ImGui.Button(L.IsChinese ? "创建分轨" : "Create branch", default) != 0)
                CreateBranchFromSelection();
            ImGui.EndDisabled();
            if (!CanCreateBranch())
                WidgetDraw.TextDisabled(L.IsChinese
                    ? "在主轨单选一个非首砖后才能创建分轨。"
                    : "Select one non-first main tile to create a branch.");
        }

        ImGui.BeginDisabled((byte)(CanCreateBranch() ? 0 : 1));
        if (EditorControls.AnimatedButton(L.IsChinese ? "导入谱面为分轨…" : "Import chart as branch…"))
            ImportBranchChart();
        ImGui.EndDisabled();
        WidgetDraw.ItemTooltip(L.IsChinese ? "以主轨选中的非首砖为起点，导入 .adofai / .json 谱面。"
            : "Import an .adofai / .json chart at the selected non-first main tile.");
        if (_branchFileStatus is { } status) ImGui.TextWrapped(status);

        foreach (string diagnostic in main.BranchDiagnostics)
            ImGui.TextWrapped(diagnostic);
        ImGui.Separator();
        string? renameId = null;
        string? deleteId = null;
        string? openId = null;
        string editStart = L.IsChinese ? "修改起点…" : "Change start…";
        const ImGuiTableFlags branchTableFlags = ImGuiTableFlags.ImGuiTableFlags_BordersInnerH |
            ImGuiTableFlags.ImGuiTableFlags_RowBg | ImGuiTableFlags.ImGuiTableFlags_SizingStretchProp |
            ImGuiTableFlags.ImGuiTableFlags_NoSavedSettings;
        if (ImGui.BeginTable("##branch-list", 3, (int)branchTableFlags, default, 0) != 0)
        {
            string rename = L.IsChinese ? "重命名" : "Rename";
            string delete = L.IsChinese ? "删除" : "Delete";
            ImGui.TableSetupColumn("##actions", (int)ImGuiTableColumnFlags.ImGuiTableColumnFlags_WidthFixed,
                ButtonWidth(rename) + ButtonWidth(delete) + ImGui.GetStyle()->ItemSpacing.x);
            ImGui.TableSetupColumn("##branch", (int)ImGuiTableColumnFlags.ImGuiTableColumnFlags_WidthStretch);
            ImGui.TableSetupColumn("##start", (int)ImGuiTableColumnFlags.ImGuiTableColumnFlags_WidthFixed,
                ButtonWidth(editStart));
            foreach (BranchTrack branch in main.Branches)
            {
                bool isActive = branch.Id == _activeBranchId;
                string label = $"{branch.Name} · F{branch.AnchorFloor} · {branch.FloorCount}" +
                    (branch.AnchorValid ? "" : L.IsChinese ? " · 失效" : " · invalid");
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                if (ImGui.Button(rename + "##" + branch.Id, default) != 0)
                    renameId = branch.Id;
                ImGui.SameLine();
                if (ImGui.Button(delete + "##" + branch.Id, default) != 0)
                    deleteId = branch.Id;

                ImGui.TableSetColumnIndex(1);
                ImGui.AlignTextToFramePadding();
                if (ImGui.Selectable(label + "##" + branch.Id, (byte)(isActive ? 1 : 0), 0,
                        WidgetDraw.V2(0, ImGui.GetFrameHeight())) != 0)
                    openId = branch.Id;
                if (_renameBranchId == branch.Id)
                {
                    ImGui.SetNextItemWidth(-1);
                    if (EditText("##branch-name-" + branch.Id, L.IsChinese ? "名称" : "Name",
                            branch.Name, live: false, (int)ImGuiInputTextFlags.ImGuiInputTextFlags_AutoSelectAll) is { } name)
                    {
                        if (!string.IsNullOrWhiteSpace(name))
                            main.UpdateBranch(branch with { Name = name.Trim() });
                        _renameBranchId = null;
                    }
                }

                ImGui.TableSetColumnIndex(2);
                DrawBranchAnchorEditor(main, branch, editStart);
            }
            ImGui.EndTable();
        }

        if (main.Branches.Count == 0)
            WidgetDraw.TextDisabled(L.IsChinese ? "尚未创建分轨。" : "No branches have been created.");

        if (renameId is not null)
            _renameBranchId = renameId;
        if (deleteId is not null)
        {
            _deleteBranchId = deleteId;
            ImGui.OpenPopup(L.IsChinese ? "删除分轨###delete-branch" : "Delete branch###delete-branch");
        }
        if (openId is not null)
            OpenBranch(openId);

        ImGui.Separator();
        if (ActiveBranch is { } activeBranch)
        {
            ImGui.TextUnformatted(activeBranch.Name);
            if (EditorControls.AnimatedButton(L.IsChinese ? "导出当前分轨谱面…" : "Export current branch chart…"))
                ExportBranchChart();
            WidgetDraw.ItemTooltip(L.IsChinese ? "将当前分轨（含未保存的编辑）和引用素材导出为独立谱面副本。"
                : "Export this branch, including unsaved edits and referenced assets, as a standalone chart copy.");
            WidgetDraw.TextDisabled($"Floor {activeBranch.AnchorFloor} · {activeBranch.FloorCount} tiles · {activeBranch.Merge.TimeMode}");
            DrawBranchStartModeEditor(main, activeBranch);
            if (_showMultiTrackWindow)
                WidgetDraw.TextDisabled(L.IsChinese
                    ? "请在“多轨成品”窗口中调整外观。"
                    : "Adjust appearance in the Multi-track output window.");
            else
                DrawBranchPresentationEditor(main, activeBranch);
            string preview = L.IsChinese ? "成品预览与导出…" : "Preview and export…";
            ContinueToolbar(ButtonWidth(preview));
            if (ImGui.Button(preview, default) != 0)
            {
                _showMultiTrackWindow = true;
                _focusMultiTrackWindow = true;
            }
            ImGui.TextUnformatted(L.IsChinese
                ? "分轨窗口使用独立编辑历史；Ctrl+Z 只作用于当前分轨。"
                : "This branch has an independent edit history. Ctrl+Z affects only this branch.");
        }

        string deleteTitle = L.IsChinese ? "删除分轨###delete-branch" : "Delete branch###delete-branch";
        using (WindowThemeRuntime.Push(deleteTitle))
        if (ImGui.BeginPopupModal(deleteTitle) != 0)
        {
            WindowThemeRuntime.DrawBackground();
            BranchTrack? pending = _deleteBranchId is null ? null : main.FindBranch(_deleteBranchId);
            ImGui.TextUnformatted(pending is null ? "" : L.IsChinese
                ? $"确定删除“{pending.Name}”？"
                : $"Delete “{pending.Name}”?");
            if (ImGui.Button(L.IsChinese ? "删除" : "Delete", default) != 0)
            {
                if (_deleteBranchId is { } id)
                    DeleteBranch(id);
                _deleteBranchId = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button(L.T("Cancel"), default) != 0 || Pressed(ImGuiKey.ImGuiKey_Escape))
            {
                _deleteBranchId = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        EndFramedSidePanel();
    }

    private bool DrawBranchAnchorEditor(EditorDocument document, BranchTrack branch, string label)
    {
        bool canEdit = _playbackView == PlaybackView.Edit && !_startPlayback && document.LastFloor > 0;
        ImGui.PushID(branch.Id);
        ImGui.BeginDisabled((byte)(canEdit ? 0 : 1));
        bool opened = ImGui.Button(label + "###branch-anchor", default) != 0;
        ImGui.EndDisabled();
        if (opened)
        {
            _branchAnchorDraft = branch.AnchorFloor.ToString(CultureInfo.InvariantCulture);
            ImGui.OpenPopup("##branch-anchor-popup");
        }

        bool changed = false;
        if (ImGui.BeginPopup("##branch-anchor-popup") != 0)
        {
            if (!canEdit)
                ImGui.CloseCurrentPopup();
            else
            {
                ImGui.TextUnformatted(L.IsChinese ? $"主轨起点（1–{document.LastFloor}）"
                    : $"Main track start (1–{document.LastFloor})");
                ImGui.SetNextItemWidth(160 * _uiScale);
                if (opened) ImGui.SetKeyboardFocusHere();
                _branchAnchorDraft = EditText("##floor", "", _branchAnchorDraft, live: true, extraFlags:
                    (int)(ImGuiInputTextFlags.ImGuiInputTextFlags_CharsDecimal |
                          ImGuiInputTextFlags.ImGuiInputTextFlags_AutoSelectAll)) ?? _branchAnchorDraft;
                bool enter = ImGui.IsItemFocused() != 0 &&
                    (Pressed(ImGuiKey.ImGuiKey_Enter) || Pressed(ImGuiKey.ImGuiKey_KeypadEnter));
                bool valid = int.TryParse(_branchAnchorDraft, NumberStyles.None, CultureInfo.InvariantCulture, out int floor) &&
                    floor > 0 && floor <= document.LastFloor;
                ImGui.BeginDisabled((byte)(valid ? 0 : 1));
                bool apply = ImGui.Button(L.IsChinese ? "应用" : "Apply", default) != 0;
                ImGui.EndDisabled();

                bool canUseSelection = document == _document && CanCreateBranch();
                ImGui.BeginDisabled((byte)(canUseSelection ? 0 : 1));
                bool useSelection = ImGui.Button(L.IsChinese ? "使用主轨选中砖块" : "Use selected main tile", default) != 0;
                ImGui.EndDisabled();
                int target = useSelection ? _floor : floor;
                if ((useSelection || valid && (apply || enter)) &&
                    document.SetBranchAnchor(branch.Id, target))
                {
                    changed = !branch.AnchorValid || branch.AnchorFloor != target;
                    ImGui.CloseCurrentPopup();
                }
            }
            ImGui.EndPopup();
        }
        ImGui.PopID();
        return changed;
    }

    private static readonly EditorField BranchRelativeToField = EditorCatalog.Infer("relativeTo", new JValue("Global"), "AddObject");
    private static readonly string?[] BranchRelativeToOptions = [null, .. EditorCatalog.Options(BranchRelativeToField)!
        .Where(option => option != "LastPosition")];

    private static string BranchRelativeToLabel(string? option) => option is null
        ? L.IsChinese ? "锚点偏移" : "Anchor offset"
        : L.Option(option, BranchRelativeToField);

    private bool DrawBranchStartModeEditor(EditorDocument document, BranchTrack branch)
    {
        bool changed = false;
        ImGui.TextUnformatted(L.IsChinese ? "对齐方式" : "Alignment");
        ImGui.SetNextItemWidth(-1);
        string current = branch.FirstHitAligned
            ? L.IsChinese ? "首落点对齐锚点" : "First hit on anchor"
            : L.IsChinese ? "起点对齐锚点" : "Pivot on anchor";
        if (ImGui.BeginCombo("##branch-start-mode-" + branch.Id, current) != 0)
        {
            foreach (bool firstHit in new[] { false, true })
            {
                bool selected = firstHit == branch.FirstHitAligned;
                string label = firstHit
                    ? L.IsChinese ? "首落点对齐锚点" : "First hit on anchor"
                    : L.IsChinese ? "起点对齐锚点" : "Pivot on anchor";
                if (ImGui.Selectable(label + "###" + (firstHit ? "first-hit" : "pivot"),
                        (byte)(selected ? 1 : 0), 0, default) != 0 && !selected)
                    changed = document.SetBranchStartMode(branch.Id, firstHit);
                if (selected) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        WidgetDraw.ItemTooltip(L.IsChinese
            ? "导入的独立谱面选“首落点对齐锚点”，保持它单独打开时的对齐；新建分轨默认“起点对齐锚点”。"
            : "Imported standalone charts use “First hit on anchor” to keep their original alignment; new branches default to “Pivot on anchor”.");
        return changed;
    }

    private void DrawBranchPresentationEditor(EditorDocument document, BranchTrack branch)
    {
        BranchPresentation presentation = branch.Presentation;
        bool changed = false;
        void Label(string text) => ImGui.TextUnformatted(text);
        Label(L.Name("relativeTo", "AddObject"));
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##branch-relative-" + branch.Id, BranchRelativeToLabel(presentation.RelativeTo)) != 0)
        {
            foreach (string? option in BranchRelativeToOptions)
            {
                bool selected = option == presentation.RelativeTo;
                if (ImGui.Selectable(BranchRelativeToLabel(option) + "###" + (option ?? "anchor-offset"),
                        (byte)(selected ? 1 : 0), 0, default) != 0 && !selected)
                {
                    presentation = presentation with { RelativeTo = option };
                    document.SetBranchPresentation(branch.Id, presentation, new object());
                }
                if (selected) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        Label(L.IsChinese ? "横向位置 / 纵向位置" : "X / Y position");
        float x = (float)presentation.X;
        ImGui.SetNextItemWidth(Math.Max(72 * _uiScale, ImGui.GetContentRegionAvail().x * .44f));
        if (ImGui.DragFloat("##branch-x-" + branch.Id, ref x, .05f, -1000, 1000, "%.3f",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            changed = true;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        float y = (float)presentation.Y;
        if (ImGui.DragFloat("##branch-y-" + branch.Id, ref y, .05f, -1000, 1000, "%.3f",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            changed = true;
        Label(L.IsChinese ? "缩放 / 透明度" : "Scale / opacity");
        float scale = (float)presentation.Scale;
        ImGui.SetNextItemWidth(Math.Max(72 * _uiScale, ImGui.GetContentRegionAvail().x * .44f));
        if (ImGui.DragFloat("##branch-scale-" + branch.Id, ref scale, .5f, 1, 1000, "%.2f%%",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            changed = true;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        float opacity = (float)presentation.Opacity;
        if (ImGui.DragFloat("##branch-opacity-" + branch.Id, ref opacity, .5f, 0, 100, "%.2f%%",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            changed = true;
        Label(L.IsChinese ? "旋转" : "Rotation");
        ImGui.SetNextItemWidth(-1);
        float rotation = (float)presentation.Rotation;
        if (ImGui.DragFloat("##branch-rotation-" + branch.Id, ref rotation, .25f, -360, 360, "%.2f°",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            changed = true;
        if (changed)
        {
            if (!_branchPresentationEditGroups.TryGetValue(branch.Id, out object? group))
                _branchPresentationEditGroups[branch.Id] = group = new object();
            document.SetBranchPresentation(branch.Id,
                presentation with { X = x, Y = y, Scale = scale, Opacity = opacity, Rotation = rotation }, group);
        }
        else
        {
            _branchPresentationEditGroups.Remove(branch.Id);
        }
        if (ImGui.Button((L.IsChinese ? "重置外观##" : "Reset appearance##") + branch.Id, default) != 0)
        {
            document.SetBranchPresentation(branch.Id, new BranchPresentation(), new object());
            _branchPresentationEditGroups.Remove(branch.Id);
        }
    }
}
