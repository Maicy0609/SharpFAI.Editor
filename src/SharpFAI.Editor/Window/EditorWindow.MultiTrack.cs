using ImGui4NET;
using SharpFAI.Player;
using Newtonsoft.Json.Linq;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using SharpFAI.ChartComposition;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Storage;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Engine;
using SharpFAI.Serialization;
using SharpFAI.ModApi;
using Thrust.Scene;
#if !ANDROID
using NativeFileDialog;
#endif

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private static string MultiTrackWindow =>
        (L.IsChinese ? "多轨成品" : "Multi-track output") + "###multi-track-output";

    private bool _showMultiTrackWindow;
    private bool _focusMultiTrackWindow;
    private bool _multiTrackWindowFocused;
    private bool _multiTrackCanToggle;
    private bool _multiTrackGrid = true;
    private bool _multiTrackFollowPlanets = true;
    private bool _multiTrackPan;
    private bool _multiTrackFreeView;
    private readonly Camera2D _multiTrackGridCamera = new();
    private float _multiTrackGridTileSpacing;
    private Vector2 _multiTrackGridAnchor;
    private string? _multiTrackGridBranchName;
    private (Vector2 Position, float ZoomPerHeight, float Rotation)? _multiTrackCamera;
    private LevelRenderer? _multiTrackPreview;
    private MultiTrackRevision? _multiTrackPendingRevision;
    private MultiTrackSnapshot? _multiTrackSnapshot;
    private double _multiTrackReloadAt = double.NaN;
    private double? _multiTrackPreviewTime;
    private string? _multiTrackJumpBranch;
    private string? _multiTrackGridBranch;
    private MultiTrackStart? _multiTrackFrameBranch;
    private bool _multiTrackPreviewSeekPending;
    private bool _multiTrackFrameAvailable;
    private int _multiTrackFbo;
    private int _multiTrackTexture;
    private int _multiTrackWidth;
    private int _multiTrackHeight;
    private string? _multiTrackError;
    private string? _multiTrackExportStatus;

    private sealed record MultiTrackRevision(EditorDocument Document, int Version, string SourcePath,
        EditorDocument.BranchDraft? Draft, int BranchVersion, bool SkipAudio);

    private readonly record struct MultiTrackStart(int AnchorFloor, Vector2 Anchor, Vector2 Offset, string Name, string? RelativeTo,
        string? PlanetTag)
    {
        public bool IsScreenRelative => RelativeTo is "Camera" or "CameraAspect";

        public Vector2 WorldOrigin(LevelRenderer renderer) => RelativeTo switch
        {
            null => Anchor * renderer.TileSpacing,
            "Tile" => renderer.DecorationFloor(AnchorFloor, false).Center,
            "RedPlanet" or "BluePlanet" or "GreenPlanet" => renderer.DecorationPlanet(RelativeTo),
            _ => Vector2.Zero,
        };
    }

    private sealed record MultiTrackSnapshot(JObject Chart, string SourcePath,
        Dictionary<string, MultiTrackStart> Starts);

    private void DrawMultiTrackWindow()
    {
        if (!_showMultiTrackWindow)
        {
            if (_multiTrackPendingRevision is not null)
                DisposeMultiTrackPreview();
            return;
        }
        if (_focusMultiTrackWindow)
        {
            ImGui.SetNextWindowFocus();
            _focusMultiTrackWindow = false;
        }
        ImGui.SetNextWindowSize(WidgetDraw.V2(980 * _uiScale, 620 * _uiScale),
            (int)ImGuiCond.ImGuiCond_FirstUseEver);
        using var theme = WindowThemeRuntime.Push(MultiTrackWindow);
        bool visible = ImGui.Begin(MultiTrackWindow, ref _showMultiTrackWindow) != 0;
        _multiTrackWindowFocused = ImGui.IsWindowFocused((int)ImGuiFocusedFlags.ImGuiFocusedFlags_RootAndChildWindows) != 0;
        if (!visible)
        {
            ImGui.End();
            if (!_showMultiTrackWindow)
                DisposeMultiTrackPreview();
            else if (_multiTrackPreview?.IsPlaying == true)
                _multiTrackPreview.Pause();
            return;
        }

        WindowThemeRuntime.DrawBackground();
        EditorDocument document = _branchMain ?? _document;
        if (_multiTrackPendingRevision is { } previous && previous.Document != document)
            DisposeMultiTrackPreview();
        IReadOnlyList<BranchTrack> branches = document.Branches;
        if (branches.Count == 0)
        {
            DisposeMultiTrackPreview();
            ImGui.TextWrapped(L.IsChinese
                ? "当前谱面没有可分轨。请先创建至少一条分轨。"
                : "This chart has no branch tracks. Create at least one branch first.");
            ImGui.End();
            return;
        }

        float availableWidth = ImGui.GetContentRegionAvail().x;
        float settingsWidth = Math.Min(Math.Clamp(availableWidth * .32f, 230 * _uiScale, 360 * _uiScale),
            availableWidth * .46f);
        if (ImGui.BeginChild("##multi-track-settings", WidgetDraw.V2(settingsWidth, 0),
                (int)ImGuiChildFlags.ImGuiChildFlags_Borders) != 0)
        {
            ImGui.TextUnformatted(L.IsChinese ? "分轨设置" : "Branch settings");
            ImGui.TextWrapped(L.IsChinese ? "X / Y 使用所选参照系的装饰物坐标。"
                : "X / Y use decoration coordinates in the selected reference frame.");
            ImGui.Separator();
            foreach (BranchTrack branch in branches)
            {
                ImGui.PushID(branch.Id);
                bool open = ImGui.CollapsingHeader(branch.Name,
                    (int)ImGuiTreeNodeFlags.ImGuiTreeNodeFlags_DefaultOpen) != 0;
                if (open)
                {
                    string editStart = L.IsChinese ? $"修改起点 F{branch.AnchorFloor}…" : $"Change start F{branch.AnchorFloor}…";
                    if (DrawBranchAnchorEditor(document, branch, editStart))
                        _multiTrackJumpBranch = branch.Id;
                    if (ImGui.Button(L.IsChinese ? "跳到入场" : "Jump to entry", default) != 0)
                        _multiTrackJumpBranch = branch.Id;
                    if (DrawBranchStartModeEditor(document, branch))
                        _multiTrackJumpBranch = branch.Id;
                    DrawBranchPresentationEditor(document, branch);
                    ImGui.Separator();
                }
                ImGui.PopID();
            }
        }
        ImGui.EndChild();

        ImGui.SameLine();
        if (ImGui.BeginChild("##multi-track-preview", default,
                (int)ImGuiChildFlags.ImGuiChildFlags_Borders,
                (int)(ImGuiWindowFlags.ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags.ImGuiWindowFlags_NoScrollWithMouse)) != 0)
        {
            DrawMultiTrackPreview(document);
        }
        ImGui.EndChild();
        ImGui.End();

        if (!_showMultiTrackWindow)
            DisposeMultiTrackPreview();
    }

    private void DrawMultiTrackPreview(EditorDocument document)
    {
        double now = _playbackClock.Elapsed.TotalSeconds;
        var draft = GetBranchDraft(document);
        MultiTrackRevision revision = new(document, document.ChangeVersion, document.PlaybackPath,
            draft, draft?.Document.ChangeVersion ?? 0, _applicationSettings.SkipAudio);
        if (revision != _multiTrackPendingRevision)
        {
            _multiTrackReloadAt = now + (_multiTrackPendingRevision is null ? 0 : .12);
            _multiTrackPendingRevision = revision;
            _multiTrackExportStatus = null;
            if (_multiTrackPreview?.IsPlaying == true)
                _multiTrackPreview.Pause();
        }
        if (!double.IsNaN(_multiTrackReloadAt) && now >= _multiTrackReloadAt)
            LoadMultiTrackPreview(revision);

        LevelRenderer? renderer = _multiTrackPreview;
        bool mainPlaying = _startPlayback || _playback?.IsPlaying == true;
        if (mainPlaying && renderer?.IsPlaying == true)
            renderer.Pause();
        bool wasPlaying = renderer?.IsPlaying == true;
        renderer?.Tick(now);

        if (renderer?.LoadError is { } loadError)
            FailMultiTrackPreview(loadError);
        bool updating = !double.IsNaN(_multiTrackReloadAt) || renderer?.IsLoading == true;
        bool ready = !updating && _multiTrackError is null && renderer?.Level is not null && _multiTrackSnapshot is not null;
        if (ready && renderer is not null && _multiTrackSnapshot is { } snapshot)
        {
            if (_multiTrackJumpBranch is not null || _multiTrackPreviewSeekPending)
            {
                string? branchId = _multiTrackJumpBranch;
                _multiTrackJumpBranch = null;
                if (branchId is null && _multiTrackPreviewTime is null)
                    branchId = snapshot.Starts.MinBy(pair => pair.Value.AnchorFloor).Key;
                if (branchId is not null && snapshot.Starts.TryGetValue(branchId, out var start) &&
                    renderer.EditorTiming?.EntryTimes is { } entries && (uint)start.AnchorFloor < (uint)entries.Length)
                {
                    _multiTrackCamera = null;
                    // Jump to the starting pivot, before the branch begins moving toward floor one.
                    SeekMultiTrack(renderer, entries[start.AnchorFloor] - .001);
                    _multiTrackGridBranch = branchId;
                    _multiTrackFrameBranch = start;
                }
                else if (_multiTrackPreviewSeekPending)
                {
                    var camera = _multiTrackCamera;
                    SeekMultiTrack(renderer, _multiTrackPreviewTime ?? 0);
                    if (camera is { } view)
                    {
                        renderer.Pan(Vector2.Zero);
                        renderer.Camera.Position = view.Position;
                        renderer.Camera.Zoom = Math.Clamp(view.ZoomPerHeight * renderer.Camera.ViewportHeight,
                            renderer.Camera.MinZoom, renderer.Camera.MaxZoom);
                        renderer.Camera.Rotation = view.Rotation;
                        renderer.Camera.MarkDirty();
                        _multiTrackFreeView = true;
                    }
                    _multiTrackCamera = null;
                }
                _multiTrackPreviewSeekPending = false;
            }
            if (wasPlaying)
                _multiTrackPreviewTime = renderer.PlayTime;
        }

        _multiTrackCanToggle = ready && !mainPlaying;
        ImGui.BeginDisabled((byte)(_multiTrackCanToggle ? 0 : 1));
        bool playing = renderer?.IsPlaying == true;
        if (ImGui.Button(playing ? L.T("Pause") : L.T("Play"), default) != 0 && renderer is not null)
        {
            ToggleMultiTrackPlayback(renderer);
            _multiTrackCanToggle = false;
        }
        ImGui.EndDisabled();

        ImGui.BeginDisabled((byte)(ready ? 0 : 1));
        ImGui.SameLine();
        if (ImGui.Button(L.T("Reset"), default) != 0 && renderer is not null)
            SeekMultiTrack(renderer, 0);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        float duration = renderer is null ? 0 : (float)Math.Max(0, renderer.Duration);
        float time = (float)Math.Clamp(_multiTrackPreviewTime ?? 0, 0, duration);
        if (duration > 0 && ImGui.SliderFloat("##multi-track-time", ref time, 0, duration, "%.3f s",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0 && renderer is not null)
            SeekMultiTrack(renderer, time);
        ImGui.EndDisabled();

        ImGui.Checkbox(L.IsChinese ? "参考网格" : "Grid overlay", ref _multiTrackGrid);
        WidgetDraw.ItemTooltip(L.IsChinese ? "网格使用分轨的参照系。滚轮或双指缩放，暂停时可拖动平移。"
            : "The grid uses the branch reference frame. Scroll or pinch to zoom, and drag to pan while paused.");
        string resetView = L.IsChinese ? "重置视角" : "Reset view";
        ContinueToolbar(ButtonWidth(resetView));
        ImGui.BeginDisabled((byte)(ready && (_multiTrackFreeView || renderer?.PreviewZoomMultiplier != 1f) ? 0 : 1));
        if (ImGui.Button(resetView, default) != 0 && renderer is not null)
        {
            renderer.PreviewZoomMultiplier = 1f;
            if (_multiTrackFreeView)
                SeekMultiTrack(renderer, _multiTrackPreviewTime ?? 0);
        }
        ImGui.EndDisabled();
        if (_multiTrackGridBranch is { } selectedBranch && _multiTrackSnapshot is { } selectedSnapshot &&
            selectedSnapshot.Starts.TryGetValue(selectedBranch, out MultiTrackStart selectedStart) && selectedStart.IsScreenRelative)
            WidgetDraw.TextDisabled(L.IsChinese ? "分轨镜头独立跟随" : "Branch camera follows independently");
        else
        {
            ImGui.Checkbox(L.IsChinese ? "镜头跟随分轨" : "Follow branch", ref _multiTrackFollowPlanets);
            WidgetDraw.ItemTooltip(L.IsChinese ? "成品预览的镜头跟随最近跳转到的分轨。"
                : "Follow the branch you last jumped to.");
        }

        if (_multiTrackError is { } error)
            ImGui.TextWrapped(error);
        else if (updating)
            WidgetDraw.TextDisabled(L.IsChinese ? "正在生成成品预览…" : "Building output preview…");
        else if (_multiTrackExportStatus is { } status)
            ImGui.TextWrapped(status);

        ImVec2 size = ImGui.GetContentRegionAvail();
        size.x = Math.Max(1, size.x);
        size.y = Math.Max(1, size.y - ImGui.GetFrameHeightWithSpacing());
        bool frameCurrent = false;
        if (ready && renderer is not null)
        {
            try { frameCurrent = RenderMultiTrackFrame(renderer, size); }
            catch (Exception renderError)
            {
                FailMultiTrackPreview(renderError.Message);
                ready = false;
            }
        }
        DrawMultiTrackImage(size);
        if (frameCurrent && renderer is not null)
            UpdateMultiTrackGridFrame(renderer);
        if (_multiTrackGrid && _multiTrackFrameAvailable)
            DrawMultiTrackGrid();
        if (frameCurrent && renderer is not null)
            NavigateMultiTrackImage(renderer);

        ImGui.BeginDisabled((byte)(frameCurrent ? 0 : 1));
        if (ImGui.Button(L.IsChinese ? "导出新的 .adofai 成品…" : "Export new .adofai output…",
                WidgetDraw.V2(-1, 0)) != 0 && _multiTrackSnapshot is { } export)
            ExportMultiTrack(export);
        ImGui.EndDisabled();
    }

    private void ToggleMultiTrackPlayback(LevelRenderer renderer)
    {
        if (renderer.IsPlaying)
        {
            renderer.Pause();
            return;
        }
        double startTime = _multiTrackPreviewTime ?? 0;
        SeekMultiTrack(renderer, startTime >= renderer.Duration - 1e-6 ? 0 : startTime);
        renderer.Play();
    }

    private void SeekMultiTrack(LevelRenderer renderer, double time)
    {
        renderer.Pause();
        if (_multiTrackFreeView)
            renderer.ResetView();
        _multiTrackFreeView = false;
        _multiTrackPan = false;
        _multiTrackFrameBranch = null;
        _multiTrackPreviewTime = Math.Clamp(time, 0, renderer.Duration);
        renderer.SetRuntimeTrackMode(true);
        renderer.Seek(_multiTrackPreviewTime.Value);
        // Seeking to zero restarts the renderer and leaves runtime track mode.
        renderer.SetRuntimeTrackMode(true);
    }

    private void LoadMultiTrackPreview(MultiTrackRevision revision)
    {
        _multiTrackReloadAt = double.NaN;
        try
        {
            var branches = revision.Document.SnapshotBranches(revision.Draft);
            BranchCompositionResult result = revision.Document.ComposeBranches(branches);
            Level level = new(result.Chart.ToObject<Dictionary<string, object>>()
                ?? throw new InvalidDataException("The composed chart could not be converted."));
            var starts = new Dictionary<string, MultiTrackStart>();
            foreach (BranchTrack branch in branches)
            {
                BranchPlacement placement = result.BranchPlacements[branch.Id];
                starts.Add(branch.Id, new(placement.EntryFloor,
                    new Vector2((float)placement.AnchorX, (float)placement.AnchorY),
                    new Vector2((float)branch.Presentation.X, (float)branch.Presentation.Y), branch.Name,
                    branch.Presentation.RelativeTo, placement.PlanetTag));
            }
            if (_multiTrackFreeView && _multiTrackPreview is { IsLoading: false } current)
                _multiTrackCamera = (current.Camera.Position, current.Camera.Zoom / current.Camera.ViewportHeight,
                    current.Camera.Rotation);
            _multiTrackPreview ??= new LevelRenderer
            {
                Mods = _modUi?.Host,
                ModTarget = UiHost.Editor,
            };
            _multiTrackPreview.ApplyVisualSettings(_applicationSettings);
            _multiTrackPreview.AudioDelayMs = _applicationSettings.AudioDelayMs;
            _multiTrackPreview.SkipAudio = revision.SkipAudio;
            int master = (_applicationSettings.MasterVolume * _auditionVolume + 50) / 100;
            _multiTrackPreview.SetPlaybackOutputVolumes(master, _applicationSettings.MusicVolume,
                _applicationSettings.HitsoundVolume);
            _multiTrackPreview.Load(level, revision.SourcePath);
            _multiTrackSnapshot = new(result.Chart, revision.SourcePath, starts);
            _multiTrackPreviewSeekPending = true;
            _multiTrackError = null;
        }
        catch (Exception error)
        {
            FailMultiTrackPreview(error.Message);
        }
    }

    private void DrawMultiTrackImage(ImVec2 size) =>
        DrawInteractiveCanvasImage("##multi-track-image", size, _multiTrackFrameAvailable ? _multiTrackTexture : 0);

    private void FrameMultiTrackBranch(LevelRenderer renderer, MultiTrackStart start)
    {
        if (start.IsScreenRelative)
            return;
        var camera = renderer.Camera;
        Vector2 anchor = start.WorldOrigin(renderer);
        Vector2 branch = anchor + start.Offset * renderer.TileSpacing;
        float zoomMultiplier = renderer.PreviewZoomMultiplier;
        float margin = renderer.TileSpacing * camera.Zoom * zoomMultiplier;
        Vector2 center = new Vector2(camera.ViewportWidth, camera.ViewportHeight) * .5f;
        Vector2 pixel = center + (camera.WorldToScreen(branch) - center) * zoomMultiplier;
        if (pixel.X >= margin && pixel.X <= camera.ViewportWidth - margin &&
            pixel.Y >= margin && pixel.Y <= camera.ViewportHeight - margin)
            return;

        renderer.Pan(Vector2.Zero);
        Vector2 midpoint = (branch + anchor) * .5f;
        Vector2 radius = new(Vector2.Distance(branch, anchor) * .5f + renderer.TileSpacing);
        float zoom = camera.Zoom;
        camera.FrameWorldRect(midpoint - radius, midpoint + radius);
        camera.Zoom = Math.Clamp(Math.Min(camera.Zoom / zoomMultiplier, zoom), camera.MinZoom, camera.MaxZoom);
        _multiTrackFreeView = true;
    }

    private void NavigateMultiTrackImage(LevelRenderer renderer)
    {
        const int left = (int)ImGuiMouseButton.ImGuiMouseButton_Left;
        if (renderer.IsPlaying || ImGui.IsMouseDown(left) == 0)
            _multiTrackPan = false;
        ImGuiIO* io = ImGui.GetIO();
        ImVec2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
        Vector2 pixelsPerPoint = new(renderer.Camera.ViewportWidth / (max.x - min.x),
            renderer.Camera.ViewportHeight / (max.y - min.y));
        if (ImGui.IsItemHovered() != 0)
        {
            _multiTrackPan |= !renderer.IsPlaying && ImGui.IsMouseClicked(left) != 0;
            if (io->MouseWheel != 0)
            {
                if (renderer.IsPlaying)
                {
                    renderer.PreviewZoomMultiplier = Math.Clamp(renderer.PreviewZoomMultiplier *
                        MathF.Exp(io->MouseWheel * .15f), .05f, 20f);
                }
                else
                {
                    KeepFollowedCameraForNavigation(renderer);
                    Vector2 center = new Vector2(renderer.Camera.ViewportWidth, renderer.Camera.ViewportHeight) * .5f;
                    Vector2 cursor = new Vector2(io->MousePos.x - min.x, io->MousePos.y - min.y) * pixelsPerPoint;
                    renderer.Zoom(io->MouseWheel, center + (cursor - center) / renderer.PreviewZoomMultiplier);
                    _multiTrackFreeView = true;
                }
            }
        }
        if (_multiTrackPan && ImGui.IsMouseDragging(left, 3) != 0)
        {
            KeepFollowedCameraForNavigation(renderer);
            renderer.Pan(WidgetDraw.ToVector2(io->MouseDelta) * pixelsPerPoint / renderer.PreviewZoomMultiplier);
            _multiTrackFreeView = true;
        }
    }

    private void KeepFollowedCameraForNavigation(LevelRenderer renderer)
    {
        if (!_multiTrackFreeView && renderer.PreviewPlanetFollowTag is not null)
            renderer.Camera.Position = renderer.RenderedCamera.Position;
    }

    private void UpdateMultiTrackGridFrame(LevelRenderer renderer)
    {
        Camera2D camera = _multiTrackGridCamera;
        (camera.Position, camera.Zoom, camera.Rotation) = renderer.RenderedCamera;
        camera.ViewportWidth = _multiTrackWidth;
        camera.ViewportHeight = _multiTrackHeight;
        _multiTrackGridTileSpacing = renderer.TileSpacing;
        _multiTrackGridAnchor = Vector2.Zero;
        _multiTrackGridBranchName = null;
        if (_multiTrackGridBranch is not { } branchId || _multiTrackSnapshot is not { } snapshot ||
            !snapshot.Starts.TryGetValue(branchId, out MultiTrackStart start))
            return;

        _multiTrackGridBranchName = start.Name;
        if (start.IsScreenRelative)
        {
            // Camera uses the full width for X, while CameraAspect uses the height for both axes.
            if (start.RelativeTo == "Camera")
                camera.ViewportWidth = _multiTrackHeight;
            camera.Position = Vector2.Zero;
            camera.Rotation = 0f;
            camera.Zoom = .05f * _multiTrackHeight;
            _multiTrackGridTileSpacing = 1;
        }
        else
            _multiTrackGridAnchor = start.WorldOrigin(renderer);
    }

    private void DrawMultiTrackGrid()
    {
        Camera2D camera = _multiTrackGridCamera;
        float tileSpacing = _multiTrackGridTileSpacing;
        if (!float.IsFinite(camera.Zoom) || camera.Zoom <= 0 || !float.IsFinite(tileSpacing) || tileSpacing <= 0)
            return;

        ImVec2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
        Vector2 viewport = new(camera.ViewportWidth, camera.ViewportHeight);
        Vector2 pointsPerPixel = new((max.x - min.x) / viewport.X, (max.y - min.y) / viewport.Y);
        if (pointsPerPixel.X <= 0 || pointsPerPixel.Y <= 0)
            return;
        Vector2 anchor = _multiTrackGridAnchor;
        Vector2 origin = WidgetDraw.ToVector2(min);
        Vector2 a = camera.ScreenToWorld(Vector2.Zero) - anchor;
        Vector2 b = camera.ScreenToWorld(viewport) - anchor;
        Vector2 c = camera.ScreenToWorld(new Vector2(viewport.X, 0)) - anchor;
        Vector2 d = camera.ScreenToWorld(new Vector2(0, viewport.Y)) - anchor;
        Vector2 lower = Vector2.ComponentMin(Vector2.ComponentMin(a, b), Vector2.ComponentMin(c, d));
        Vector2 upper = Vector2.ComponentMax(Vector2.ComponentMax(a, b), Vector2.ComponentMax(c, d));
        if (!float.IsFinite(lower.X) || !float.IsFinite(lower.Y) || !float.IsFinite(upper.X) || !float.IsFinite(upper.Y))
            return;

        double stride = tileSpacing;
        double minimum = Math.Max(20 * _uiScale / ((double)camera.Zoom * Math.Min(pointsPerPixel.X, pointsPerPixel.Y)),
            Math.Max((double)upper.X - lower.X, (double)upper.Y - lower.Y) / 100);
        while (stride < minimum) stride *= 5;

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImDrawList.PushClipRect(draw, min, max, 1);
        Lines(lower.X, upper.X, vertical: true);
        Lines(lower.Y, upper.Y, vertical: false);
        string originLabel = _multiTrackGridBranchName ?? (L.IsChinese ? "世界坐标" : "World");
        string readout = $"{originLabel} · {stride / tileSpacing:G} {(L.IsChinese ? "格" : "units")}";
        if (ImGui.IsItemHovered() != 0)
        {
            Vector2 pointer = (WidgetDraw.ToVector2(ImGui.GetIO()->MousePos) - origin) / pointsPerPixel;
            Vector2 position = (camera.ScreenToWorld(pointer) - anchor) / tileSpacing;
            readout = $"X {position.X:0.00}  Y {position.Y:0.00}   ·   {readout}";
        }
        ImVec2 readoutMin = WidgetDraw.V2(min.x + 6 * _uiScale, min.y + 6 * _uiScale);
        ImVec2 readoutSize = ImGui.CalcTextSize(readout);
        ImDrawList.AddRectFilled(draw, readoutMin,
            WidgetDraw.V2(readoutMin.x + readoutSize.x + 12 * _uiScale, readoutMin.y + readoutSize.y + 6 * _uiScale),
            WidgetDraw.U32(15, 23, 35, 220), 3 * _uiScale);
        ImDrawList.AddText(draw, WidgetDraw.V2(readoutMin.x + 6 * _uiScale, readoutMin.y + 3 * _uiScale),
            WidgetDraw.U32(231, 240, 251), readout);
        ImDrawList.PopClipRect(draw);

        ImVec2 Screen(Vector2 local) => WidgetDraw.V2(origin + camera.WorldToScreen(local + anchor) * pointsPerPixel);

        void Lines(float first, float last, bool vertical)
        {
            double start = Math.Ceiling(first / stride);
            for (int i = 0; i <= 100; i++)
            {
                double index = start + i;
                float position = (float)(index * stride);
                if (position > last) break;
                ImVec2 from = Screen(vertical ? new(position, lower.Y) : new(lower.X, position));
                ImVec2 to = Screen(vertical ? new(position, upper.Y) : new(upper.X, position));
                uint color = index == 0 ? (vertical ? WidgetDraw.U32(108, 216, 171, 210) : WidgetDraw.U32(242, 130, 134, 210))
                    : index % 5 == 0 ? WidgetDraw.U32(158, 194, 233, 135) : WidgetDraw.U32(158, 194, 233, 65);
                ImDrawList.AddLine(draw, from, to, color, index == 0 ? 1.5f : 1);
            }
        }
    }

    private bool RenderMultiTrackFrame(LevelRenderer renderer, ImVec2 size)
    {
        ImVec2 scale = ImGui.GetIO()->DisplayFramebufferScale;
        int width = Math.Max(1, (int)(size.x * scale.x));
        int height = Math.Max(1, (int)(size.y * scale.y));
        int previousDraw = GL.GetInteger(GetPName.DrawFramebufferBinding);
        int previousRead = GL.GetInteger(GetPName.ReadFramebufferBinding);
        int* viewport = stackalloc int[4];
        GL.GetInteger(GetPName.Viewport, viewport);
        try
        {
            if (_multiTrackFbo == 0)
            {
                _multiTrackFbo = GL.GenFramebuffer();
                _multiTrackTexture = GL.GenTexture();
            }
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _multiTrackFbo);
            if (width != _multiTrackWidth || height != _multiTrackHeight)
            {
                _multiTrackFrameAvailable = false;
                GL.BindTexture(TextureTarget.Texture2D, _multiTrackTexture);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgb8, width, height,
                    0, PixelFormat.Rgb, PixelType.UnsignedByte, 0);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                    (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                    (int)TextureMinFilter.Linear);
                GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.Texture2D, _multiTrackTexture, 0);
                if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
                    throw new InvalidOperationException(L.T("PreviewBufferError"));
                _multiTrackWidth = width;
                _multiTrackHeight = height;
            }
            if (renderer.Camera.ViewportWidth != width || renderer.Camera.ViewportHeight != height)
                renderer.Resize(width, height);
            if (_multiTrackFrameBranch is { } start)
            {
                _multiTrackFrameBranch = null;
                FrameMultiTrackBranch(renderer, start);
            }
            GL.Viewport(0, 0, width, height);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.DepthTest);
            GL.Disable(EnableCap.ScissorTest);
            renderer.SetEditorTilesOnly(false);
            renderer.ShowDecorations = true;
            renderer.ShowPositionTrackGuides = false;
            renderer.PreviewPlanetFollowTag = _multiTrackFollowPlanets && !_multiTrackFreeView &&
                _multiTrackGridBranch is { } branchId && _multiTrackSnapshot is { } snapshot &&
                snapshot.Starts.TryGetValue(branchId, out MultiTrackStart follow) && !follow.IsScreenRelative
                ? follow.PlanetTag : null;
            Vector4 background = renderer.BackgroundColor;
            background.W = 1;
            if (renderer.ShouldStageEditorPreview)
            {
                bool rendered = renderer.TryRenderEditorPreview(background);
                _multiTrackFrameAvailable |= rendered;
                return rendered;
            }
            GL.ClearColor(background.X, background.Y, background.Z, background.W);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            renderer.RenderAfterClear(background);
            _multiTrackFrameAvailable = true;
            return true;
        }
        finally
        {
            renderer.EditorFloorOutlineFilter = null;
            renderer.EditorDecorationOutlineFilter = null;
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, previousDraw);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, previousRead);
            GL.Viewport(viewport[0], viewport[1], viewport[2], viewport[3]);
        }
    }

    private void ExportMultiTrack(MultiTrackSnapshot snapshot)
    {
        try
        {
            string source = Path.GetFullPath(snapshot.SourcePath);
            string suggested = Path.GetFileNameWithoutExtension(source) + "-multitrack.adofai";
#if ANDROID
            if (_androidSaveDialog?.Invoke(suggested, path =>
                {
                    if (path is not null) WriteMultiTrackExport(snapshot, path);
                }, false) != true)
                throw new InvalidOperationException("Android file dialog is unavailable.");
#else
            string? file = NativeFileDialog.NativeFileDialog.GetFileDialog()?.SaveFile(
                L.IsChinese ? "导出多轨成品" : "Export multi-track output",
                Path.GetDirectoryName(source)!, suggested,
                new SaveFileFilter { Filter = new() { ["ADOFAI"] = "adofai" } });
            if (string.IsNullOrWhiteSpace(file))
                return;
            WriteMultiTrackExport(snapshot, file);
#endif
        }
        catch (Exception error)
        {
            _multiTrackExportStatus = error.Message;
        }
    }

    private void WriteMultiTrackExport(MultiTrackSnapshot snapshot, string path)
    {
        try
        {
            string destination = EditorFileStorage.SaveMultiTrackOutput(path, snapshot.Chart, snapshot.SourcePath);
            _multiTrackExportStatus = L.IsChinese ? $"已导出成品：{destination}" : $"Exported output: {destination}";
        }
        catch (Exception error)
        {
            _multiTrackExportStatus = error.Message;
        }
    }

    private void FailMultiTrackPreview(string message)
    {
        ReleaseMultiTrackRenderer();
        _multiTrackError = message;
    }

    private void DisposeMultiTrackPreview()
    {
        ReleaseMultiTrackRenderer();
        _multiTrackPendingRevision = null;
        _multiTrackReloadAt = double.NaN;
        _multiTrackPreviewTime = null;
        _multiTrackJumpBranch = null;
        _multiTrackGridBranch = null;
        _multiTrackError = _multiTrackExportStatus = null;
    }

    private void ReleaseMultiTrackRenderer()
    {
        _multiTrackPreview?.Dispose();
        _multiTrackPreview = null;
        _multiTrackSnapshot = null;
        _multiTrackCamera = null;
        _multiTrackFrameBranch = null;
        _multiTrackPreviewSeekPending = _multiTrackPan = _multiTrackFreeView = false;
        _multiTrackFrameAvailable = false;
        _multiTrackWidth = _multiTrackHeight = 0;
        if (_multiTrackFbo != 0)
            GL.DeleteFramebuffer(_multiTrackFbo);
        if (_multiTrackTexture != 0)
            GL.DeleteTexture(_multiTrackTexture);
        _multiTrackFbo = 0;
        _multiTrackTexture = 0;
    }
}
