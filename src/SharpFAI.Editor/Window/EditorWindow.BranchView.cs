using ImGui4NET;
using SharpFAI.Player;
using Newtonsoft.Json.Linq;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Engine;
using SharpFAI.Serialization;
using SharpFAI.Util;
using NVector2 = System.Numerics.Vector2;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private enum CanvasPane { Main, Branch }
    private enum TrackEditCommand { Undo, Redo, Copy, Cut, Paste, Delete }

    private CanvasPane _activeCanvasPane;
    private bool _focusBranchCanvas;
    private LevelRenderer? _branchPlayback;
    private int _branchLoadedVersion = -1;
    private double _branchLoadedPlaybackRate;
    private bool _branchLoadedSkipAudio;
    private int _branchFloor;
    private int? _branchRangeAnchor;
    private bool _branchHasFloorSelection = true;
    private bool _branchHovered;
    private bool _branchPress;
    private bool _branchDrag;
    private Vector2 _branchPressPosition;
    private bool _branchFrameAvailable;
    private int _branchFbo;
    private int _branchTexture;
    private int _branchWidth;
    private int _branchHeight;
    private int _branchSelectedFloor = -1;
    private bool _preserveBranchSelectionView;
    private bool _holdBranchEditView;
    private int? _branchExitFocusFloor;
    private double _branchLocalTime;
    private double[]? _branchLoadedMainEntries;
    private int _branchLoadedAnchor = -1;
    private bool _branchLoadedFirstHitAligned;
    private int _branchFollowSeekRevision = -1;
    private bool _branchWasFollowingPlayback;
    private double _branchTailStart = double.NaN;
    private readonly Dictionary<OfficialFloorMeshBaker.Shape, NVector2[]> _branchShapeOutlines = [];
    private string? _branchEventType;
    private int _branchEventPage;

    private (int First, int Last) BranchFloorRange =>
        (Math.Min(_branchRangeAnchor ?? _branchFloor, _branchFloor),
            Math.Max(_branchRangeAnchor ?? _branchFloor, _branchFloor));

    private void DrawBranchCanvasWindow()
    {
        if (!_showBranchCanvas || _branchEditor is null)
            return;
        ImGui.SetNextWindowSize(WidgetDraw.V2(720 * _uiScale, 560 * _uiScale),
            (int)ImGuiCond.ImGuiCond_FirstUseEver);
        if (_focusBranchCanvas)
        {
            ImGui.SetNextWindowFocus();
            _focusBranchCanvas = false;
        }
        using var theme = WindowThemeRuntime.Push(BranchCanvasWindow);
        bool visible = ImGui.Begin(BranchCanvasWindow, ref _showBranchCanvas) != 0;
        if (visible)
        {
            WindowThemeRuntime.DrawBackground();
            if (ImGui.IsWindowFocused((int)ImGuiFocusedFlags.ImGuiFocusedFlags_ChildWindows) != 0 ||
                ImGui.IsWindowHovered(0) != 0 && ImGui.IsMouseClicked(0, 0) != 0)
                _activeCanvasPane = CanvasPane.Branch;
            DrawBranchCanvas();
        }
        ImGui.End();
        if (!_showBranchCanvas)
            _activeCanvasPane = CanvasPane.Main;
    }

    private void UpdateCanvasEditTargetFromFocus()
    {
        if (!_showBranchCanvas || _branchEditor is null)
        {
            _activeCanvasPane = CanvasPane.Main;
            return;
        }
        if (_canvasOnly || _focusBranchCanvas) return;

        var branch = ImGui.FindWindowByName(BranchCanvasWindow);
        var main = ImGui.FindWindowByName(_glassPreferences.WindowedCanvas
            ? _glassPreferences.CanvasMaximized ? MaximizedCanvasWindow : WindowedCanvasWindow
            : CanvasWindow);
        var settings = _showSettings ? ImGui.FindWindowByName(SettingsWindow) : null;
        var decorations = _showDecorations ? ImGui.FindWindowByName(DecorationsWindow) : null;
        for (var window = ImGui.GetCurrentContext()->NavWindow; window != null; window = window->ParentWindow)
        {
            if (window == branch)
            {
                _activeCanvasPane = CanvasPane.Branch;
                return;
            }
            if (window == main || window == settings || window == decorations)
            {
                _activeCanvasPane = CanvasPane.Main;
                return;
            }
        }
    }

    private void DrawInspectorInActiveCanvas()
    {
        WithActiveTrack(DrawInspector);
    }

    private float DrawEventPaletteInActiveCanvas(float timelineHeight)
    {
        if (BranchEditTarget is not null)
            return WithBranchEditingContext(() => DrawEventPalette(timelineHeight));
        return DrawEventPalette(timelineHeight);
    }

    private void WithActiveTrack(Action action)
    {
        if (BranchEditTarget is not null)
            WithBranchEditingContext(action);
        else
            action();
    }

    private void WithBranchEditingContext(Action action)
    {
        _ = WithBranchEditingContext(() =>
        {
            action();
            return 0;
        });
    }

    private T WithBranchEditingContext<T>(Func<T> action)
    {
        if (_branchEditor is not { } branch)
            return action();
        EditorDocument mainDocument = _document;
        LevelRenderer? mainPlayback = _playback;
        int mainFloor = _floor;
        bool mainHasSelection = _hasFloorSelection;
        int? mainRange = _rangeAnchor;
        int mainEventPage = _eventPage;
        string? mainEventType = _eventType;
        bool mainInspectDecoration = _inspectDecoration;
        JObject? mainDecoration = _decoration;
        JObject? mainCenterDecoration = _centerEditDecoration;
        JObject[] mainDecorations = _selectedDecorations.ToArray();
        int? mainPlaybackFloor = _playbackFloor;
        int? mainCenterEditFloor = _centerEditFloor;
        try
        {
            _document = branch;
            _playback = _branchPlayback;
            _floor = _branchFloor;
            _hasFloorSelection = _branchHasFloorSelection;
            _rangeAnchor = _branchRangeAnchor;
            _eventPage = _branchEventPage;
            _eventType = _branchEventType;
            _inspectDecoration = false;
            _decoration = null;
            _selectedDecorations.Clear();
            return action();
        }
        finally
        {
            _branchFloor = _floor;
            _branchHasFloorSelection = _hasFloorSelection;
            _branchRangeAnchor = _rangeAnchor;
            _branchEventPage = _eventPage;
            _branchEventType = _eventType;
            _document = mainDocument;
            _playback = mainPlayback;
            _floor = mainFloor;
            _hasFloorSelection = mainHasSelection;
            _rangeAnchor = mainRange;
            _eventPage = mainEventPage;
            _eventType = mainEventType;
            _inspectDecoration = mainInspectDecoration;
            _decoration = mainDecoration;
            _centerEditDecoration = mainCenterDecoration;
            _selectedDecorations.Clear();
            _selectedDecorations.UnionWith(mainDecorations);
            _playbackFloor = mainPlaybackFloor;
            _centerEditFloor = mainCenterEditFloor;
        }
    }

    private void UpdateBranchPlayback()
    {
        if (_branchEditor is null)
            return;
        double now = _playbackClock.Elapsed.TotalSeconds;
        double playbackRate = _playback?.PlaybackRate ?? 1;
        BranchTrack? activeBranch = ActiveBranch;
        double[]? mainEntries = _playback?.EditorTiming?.EntryTimes;
        int anchor = activeBranch is { AnchorValid: true } && mainEntries is { Length: > 0 }
            ? Math.Clamp(activeBranch.AnchorFloor, 0, mainEntries.Length - 1) : -1;
        _branchPlayback ??= new LevelRenderer
        {
            ModTarget = SharpFAI.ModApi.UiHost.Editor,
            UseExternalPlaybackClock = true,
        };
        LevelRenderer renderer = _branchPlayback;
        renderer.ApplyVisualSettings(_applicationSettings);
        renderer.AudioDelayMs = _applicationSettings.AudioDelayMs;
        renderer.SkipAudio = _applicationSettings.SkipAudio;
        int master = (_applicationSettings.MasterVolume * _auditionVolume + 50) / 100;
        int branchHitsound = _auditionMode == AuditionMode.MusicOnly ? 0 :
            _applicationSettings.HitsoundVolume * (activeBranch?.HitsoundVolume ?? 100) / 100;
        renderer.SetPlaybackOutputVolumes(master, 0, branchHitsound);
        renderer.Tick(now);

        if ((_branchLoadedVersion != _branchEditor.ChangeVersion || _branchLoadedPlaybackRate != playbackRate ||
            _branchLoadedSkipAudio != renderer.SkipAudio ||
            !ReferenceEquals(_branchLoadedMainEntries, mainEntries) || _branchLoadedAnchor != anchor ||
            _branchLoadedFirstHitAligned != (activeBranch?.FirstHitAligned ?? false)) &&
            !renderer.IsLoading)
        {
            if (_branchLoadedVersion != _branchEditor.ChangeVersion)
                _branchExitFocusFloor = null;
            Level snapshot = _branchEditor.SnapshotForPlayback();
            ApplySharedBranchViewSettings(snapshot, playbackRate);
            if (anchor >= 0 && !renderer.SkipAudio)
            {
                double[] branchEntries = FloorTimingCalculator.Calculate(snapshot).Select(floor => floor.EntryTime).ToArray();
                double coincidentAlignOffset = BranchPlaybackTiming.AlignOffset(branchEntries,
                    activeBranch?.FirstHitAligned ?? false);
                snapshot.root[LevelRenderer.PreviewDelayedHitsoundsKey] = new JArray(
                    BranchPlaybackTiming.FindCoincidentHits(branchEntries, mainEntries!,
                        mainEntries![anchor] - coincidentAlignOffset));
            }
            renderer.Load(snapshot, _branchEditor.PlaybackPath,
                keepEditorScene: renderer.Level is not null);
            _branchLoadedVersion = _branchEditor.ChangeVersion;
            _branchLoadedPlaybackRate = playbackRate;
            _branchLoadedSkipAudio = renderer.SkipAudio;
            _branchLoadedMainEntries = mainEntries;
            _branchLoadedAnchor = anchor;
            _branchLoadedFirstHitAligned = activeBranch?.FirstHitAligned ?? false;
            _branchSelectedFloor = -1;
            ResetBranchClock();
        }
        if (renderer.IsLoading || renderer.Level is null || renderer.LoadError is not null)
            return;

        _branchFloor = Math.Clamp(_branchFloor, 0, _branchEditor.LastFloor);
        bool editingBranch = _playbackView == PlaybackView.Edit && (_activeCanvasPane == CanvasPane.Branch || _holdBranchEditView);
        if (editingBranch)
        {
            ResetBranchClock();
            if (renderer.IsPlaying) renderer.Pause();
            renderer.SetRuntimeTrackMode(false);
            bool refreshSelection = _branchSelectedFloor != _branchFloor;
            var previousView = (renderer.Camera.Position, renderer.Camera.Zoom);
            SelectBranchFloorRenderer(_branchFloor);
            // A return from slowed playback can reload the renderer at normal speed.
            // Keep the focus until the editor moves to another tile, so the reload cannot undo it.
            if (refreshSelection && _branchExitFocusFloor is int reachedFloor)
                CenterEditCamera(renderer, renderer.DecorationFloor(reachedFloor, false).Center);
            else if (refreshSelection && _preserveBranchSelectionView)
                RestoreEditCamera(renderer, previousView);
            _preserveBranchSelectionView = false;
            _branchLocalTime = renderer.PlayTime - BranchTimelineOrigin(renderer);
            return;
        }

        if (_playback is not { } main || anchor < 0)
            return;
        double alignOffset = BranchPlaybackTiming.AlignOffset(
            renderer.EditorTiming?.EntryTimes ?? [], activeBranch?.FirstHitAligned ?? false);
        double local = BranchPlaybackTiming.LocalTime(main.PlayTime, mainEntries![anchor] - alignOffset);
        bool discontinuity = _branchFollowSeekRevision != main.PlaybackSeekRevision;
        bool crossedEntry = !discontinuity && _branchLocalTime < 0 && local >= 0;
        _branchLocalTime = local;
        if (local < 0)
        {
            ResetBranchClock();
            _branchFollowSeekRevision = main.PlaybackSeekRevision;
            _branchWasFollowingPlayback = main.IsPlaying;
            if (renderer.IsPlaying) renderer.Pause();
            renderer.SetRuntimeTrackMode(_playbackView != PlaybackView.Edit);
            SelectBranchFloorRenderer(0);
            return;
        }
        _branchSelectedFloor = -1;
        double origin = BranchTimelineOrigin(renderer);
        double target = BranchPlaybackTiming.RendererTime(origin, local);
        _branchFollowSeekRevision = main.PlaybackSeekRevision;
        bool mainEnded = !main.IsPlaying && main.Duration > 0 && main.PlayTime >= main.Duration - 1e-6;
        if (discontinuity || !mainEnded)
            _branchTailStart = double.NaN;
        else if (_branchWasFollowingPlayback && target < renderer.Duration)
            _branchTailStart = now;

        _branchWasFollowingPlayback = main.IsPlaying;
        bool playingTail = !double.IsNaN(_branchTailStart);
        if (playingTail)
            target += (now - _branchTailStart) * playbackRate;
        renderer.FollowPreviewClock(target, main.IsPlaying || playingTail, discontinuity,
            runtimeTrack: _playbackView != PlaybackView.Edit, audioStartTime: crossedEntry ? origin : null);
    }

    private void ResetBranchClock()
    {
        _branchFollowSeekRevision = -1;
        _branchWasFollowingPlayback = false;
        _branchTailStart = double.NaN;
    }

    private void KeepBranchViewOnReturnToEdit(bool selectPlaybackFloor)
    {
        if (_branchFollowSeekRevision < 0 || _branchLocalTime < 0 || _branchEditor is not { } editor ||
            _branchPlayback is not { IsLoading: false, Level: not null, LoadError: null } renderer)
            return;

        int floor = Math.Clamp(renderer.CurrentIndex, 0, editor.LastFloor);
        _holdBranchEditView = true;
        _branchExitFocusFloor = floor;
        _branchSelectedFloor = -1;
        if (selectPlaybackFloor)
        {
            _branchFloor = floor;
            _branchHasFloorSelection = true;
            _branchRangeAnchor = null;
        }
    }

    private void ApplySharedBranchViewSettings(Level snapshot, double playbackRate)
    {
        if (snapshot.root["settings"] is not JObject settings)
            snapshot.root["settings"] = settings = new JObject();
        BranchPlaybackTiming.ConfigurePreviewSettings(settings);
        settings["pitch"] = playbackRate * 100;
        foreach (string key in new[]
                 {
                     "relativeTo", "position", "rotation", "zoom",
                     "legacyCamRelativeTo", "pulseOnFloor", "planetEase", "planetEaseParts",
                     "planetEasePartBehavior", "tileShape", "floorIconOutlines", "stickToFloors",
                 })
        {
            if (_document.Settings[key] is { } value)
                settings[key] = value.DeepClone();
        }
    }

    private void SelectBranchFloorRenderer(int floor)
    {
        if (_branchPlayback is not { Level: not null } renderer || _branchSelectedFloor == floor)
            return;
        renderer.SelectFloor(floor);
        _branchSelectedFloor = floor;
    }

    private void DrawBranchCanvas()
    {
        if (_branchEditor is null || ActiveBranch is not { } branch)
            return;
        ImGui.TextUnformatted(L.IsChinese ? "分轨打击音" : "Branch hitsound");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120 * _uiScale);
        int volume = branch.HitsoundVolume;
        if (ImGui.SliderInt("##branch-canvas-hitsound-volume", ref volume, 0, 100, "%d%%",
                (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
            (_branchMain ?? _document).SetBranchHitsoundVolume(branch.Id, volume, _branchHitsoundEditGroup);
        WidgetDraw.ItemTooltip(L.IsChinese ? "当前分轨的独立打击音音量" : "Independent hitsound volume for this branch");
        ImGui.SameLine();
        ToolbarReadout($"{branch.Name} · F{_branchFloor}");
        LevelRenderer? renderer = _branchPlayback;
        bool ready = renderer is { IsLoading: false, LoadError: null, Level: not null };
        ToolbarReadout(ready ? Timeline.FormatPosition(_branchLocalTime) :
            renderer?.LoadError ?? (renderer?.IsLoading == true ? L.F("SyncStage", L.LoadPhase(renderer.LoadPhase)) :
                L.T("Syncing")), accent: ready);
        if (_branchLocalTime < 0)
            ToolbarReadout(L.IsChinese ? "等待锚点" : "Before anchor");

        ImVec2 size = ImGui.GetContentRegionAvail();
        size.x = Math.Max(1, size.x);
        size.y = Math.Max(1, size.y);
        if (ready)
            RenderBranchFrame(renderer!, size);
        DrawBranchImage(size);
        _branchHovered = ImGui.IsItemHovered() != 0;
        if (!ready || renderer is null)
            return;

        ImVec2 origin = ImGui.GetItemRectMin();
        ImVec2 end = ImGui.GetItemRectMax();
        ImGuiIO* io = ImGui.GetIO();
        Vector2 scale = new(_branchWidth / Math.Max(1, end.x - origin.x),
            _branchHeight / Math.Max(1, end.y - origin.y));
        Vector2 cursor = new((io->MousePos.x - origin.x) * scale.X, (io->MousePos.y - origin.y) * scale.Y);
        Vector2 delta = new(io->MouseDelta.x * scale.X, io->MouseDelta.y * scale.Y);
        if (_branchHasFloorSelection && _branchRangeAnchor is not null && _branchLoadedVersion == _branchEditor.ChangeVersion)
            DrawCanvasSpeedContext(_branchEditor, BranchFloorRange, renderer, cursor);
        if (_branchHovered && io->MouseWheel != 0)
            renderer.Zoom(io->MouseWheel, cursor);
        if (_branchHovered && ImGui.IsMouseClicked(0, 0) != 0)
        {
            _branchPress = true;
            _branchDrag = false;
            _branchPressPosition = new(io->MousePos.x, io->MousePos.y);
        }
        if (_branchPress && ImGui.IsMouseDown(0) != 0)
        {
            Vector2 moved = new(io->MousePos.x - _branchPressPosition.X, io->MousePos.y - _branchPressPosition.Y);
            if (_branchDrag || moved.LengthSquared > 16)
            {
                _branchDrag = true;
                renderer.Pan(delta);
            }
        }

        ImVec2 selected = default;
        bool hasSelected = renderer.TryGetFloorCenter(_branchFloor, out Vector2 selectedWorld);
        if (hasSelected)
        {
            Vector2 pixel = renderer.Camera.WorldToScreen(selectedWorld);
            selected = WidgetDraw.V2(origin.x + pixel.X / scale.X, origin.y + pixel.Y / scale.Y);
        }
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImDrawList.PushClipRect(draw, origin, end, 1);
        uint accent = WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_CheckMark);
        if (_branchHasFloorSelection)
        {
            var (first, last) = BranchFloorRange;
            for (int index = first; index <= last; index++)
            {
                uint color = index == _branchFloor ? accent : WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_SliderGrab, .7f);
                float width = (index == _branchFloor ? 2.5f : 1.5f) * _uiScale;
                DrawBranchFloorOutline(draw, renderer, index, origin, scale, color, width);
            }
            if (hasSelected)
                ImDrawList.AddText(draw, WidgetDraw.V2(selected.x + 8, selected.y - 8), accent,
                    $"F{_branchFloor}");
        }

        double? direction = _playbackView == PlaybackView.Edit && _activeCanvasPane == CanvasPane.Branch &&
            _branchHasFloorSelection &&
            hasSelected ? DrawDirectionGuide(draw, selected, origin, end, io->MousePos,
                io->KeyShift != 0, FineDirections, _branchHovered) : null;
        ImDrawList.PopClipRect(draw);

        if (!_branchPress || ImGui.IsMouseReleased(0) == 0)
            return;
        bool wasDrag = _branchDrag;
        _branchPress = _branchDrag = false;
        if (wasDrag)
            return;
        if (direction is { } angle)
        {
            InsertBranchTile(angle);
            return;
        }
        int floor = renderer.PickFloor(cursor);
        if (floor >= 0)
            SelectBranchFloor(floor, io->KeyShift != 0);
        else
        {
            _branchHasFloorSelection = false;
            _branchRangeAnchor = null;
        }
    }

    private void DrawBranchFloorOutline(ImDrawList* draw, LevelRenderer renderer, int floor,
        ImVec2 origin, Vector2 scale, uint color, float thickness)
    {
        if (!renderer.TryGetFloorOverlayTile(floor, out LevelRenderer.SceneTile tile,
                out _) || tile.Shape.Build().Collider is not { Length: >= 3 } collider)
            return;
        if (!_branchShapeOutlines.TryGetValue(tile.Shape, out NVector2[]? outline))
        {
            if (_branchShapeOutlines.Count >= 256)
                _branchShapeOutlines.Clear();
            _branchShapeOutlines[tile.Shape] = outline = tile.Shape.Build().Collider;
        }
        (float sin, float cos) = MathF.SinCos(tile.Rotation);
        Span<ImVec2> screen = stackalloc ImVec2[outline.Length];
        for (int i = 0; i < outline.Length; i++)
        {
            float x = outline[i].X * tile.Scale.X;
            float y = outline[i].Y * tile.Scale.Y;
            Vector2 world = new((float)tile.Center.X + x * cos - y * sin,
                (float)tile.Center.Y + x * sin + y * cos);
            Vector2 pixel = renderer.Camera.WorldToScreen(world);
            screen[i] = WidgetDraw.V2(origin.x + pixel.X / scale.X, origin.y + pixel.Y / scale.Y);
        }
        uint shadow = WidgetDraw.U32(13, 25, 37, 220);
        Stroke(screen, shadow, thickness + 2 * _uiScale);
        Stroke(screen, color, thickness);

        void Stroke(ReadOnlySpan<ImVec2> points, uint strokeColor, float width)
        {
            ImVec2 from = points[^1];
            foreach (ImVec2 point in points)
            {
                ImDrawList.AddLine(draw, from, point, strokeColor, width);
                from = point;
            }
        }
    }

    private void DrawBranchImage(ImVec2 size) =>
        DrawInteractiveCanvasImage("##branch-image", size, _branchFrameAvailable ? _branchTexture : 0);

    private void RenderBranchFrame(LevelRenderer renderer, ImVec2 size)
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
            if (_branchFbo == 0)
            {
                _branchFbo = GL.GenFramebuffer();
                _branchTexture = GL.GenTexture();
            }
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _branchFbo);
            if (width != _branchWidth || height != _branchHeight)
            {
                _branchFrameAvailable = false;
                GL.BindTexture(TextureTarget.Texture2D, _branchTexture);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgb8, width, height,
                    0, PixelFormat.Rgb, PixelType.UnsignedByte, 0);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                    (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                    (int)TextureMagFilter.Linear);
                GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                    TextureTarget.Texture2D, _branchTexture, 0);
                if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != FramebufferErrorCode.FramebufferComplete)
                    throw new InvalidOperationException(L.T("PreviewBufferError"));
                _branchWidth = width;
                _branchHeight = height;
                renderer.Resize(width, height);
            }
            GL.Viewport(0, 0, width, height);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.DepthTest);
            GL.Disable(EnableCap.ScissorTest);
            bool editing = _playbackView == PlaybackView.Edit;
            bool tilesOnly = editing && _tilesOnly;
            renderer.SetEditorTilesOnly(tilesOnly);
            renderer.ShowDecorations = !tilesOnly;
            renderer.ShowPositionTrackGuides = editing && _activeCanvasPane == CanvasPane.Branch;
            renderer.CollectDecorationQuads = false;
            var background = tilesOnly ? new Vector4(.059f, .065f, .083f, 1) : renderer.BackgroundColor;
            background.W = 1;
            if (!tilesOnly && renderer.ShouldStageEditorPreview)
            {
                if (renderer.TryRenderEditorPreview(background))
                    _branchFrameAvailable = true;
            }
            else
            {
                GL.ClearColor(background.X, background.Y, background.Z, background.W);
                GL.Clear(ClearBufferMask.ColorBufferBit);
                renderer.RenderAfterClear(background);
                _branchFrameAvailable = true;
            }
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, previousDraw);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, previousRead);
            GL.Viewport(viewport[0], viewport[1], viewport[2], viewport[3]);
        }
    }

    private void DisposeBranchPlayback()
    {
        _branchPlayback?.Dispose();
        _branchPlayback = null;
        _preserveBranchSelectionView = false;
        _holdBranchEditView = false;
        _branchExitFocusFloor = null;
        _branchLoadedVersion = -1;
        _branchLoadedMainEntries = null;
        _branchFrameAvailable = false;
        _branchWidth = _branchHeight = 0;
        if (_branchFbo != 0)
            GL.DeleteFramebuffer(_branchFbo);
        if (_branchTexture != 0)
            GL.DeleteTexture(_branchTexture);
        _branchFbo = 0;
        _branchTexture = 0;
    }

    private static double BranchTimelineOrigin(LevelRenderer renderer) =>
        renderer.EditorTiming is { EntryTimes.Length: > 0 } timing ? timing.EntryTimes[0] : 0;

    private bool TrySeekBranchPlaybackStart(LevelRenderer main, EditorDocument branch, int floor)
    {
        if (_branchEditor != branch || ActiveBranch is not { AnchorValid: true } track ||
            main.EditorTiming?.EntryTimes is not { } mainEntries || (uint)track.AnchorFloor >= (uint)mainEntries.Length)
            return false;

        var snapshot = branch.SnapshotForPlayback();
        ApplySharedBranchViewSettings(snapshot, main.PlaybackRate);
        double[] entries = FloorTimingCalculator.Calculate(snapshot).Select(item => item.EntryTime).ToArray();
        if ((uint)floor >= (uint)entries.Length)
            return false;

        double alignOffset = BranchPlaybackTiming.AlignOffset(entries, track.FirstHitAligned);
        var (start, end) = BranchPlaybackTiming.SelectionWindow(
            mainEntries[track.AnchorFloor] - alignOffset, entries, floor);
        if (!double.IsFinite(start) || !double.IsFinite(end))
            return false;
        main.Pause();
        main.SetManualPlay(false);
        main.SelectFloor(-1);
        main.SetEditorPlaybackEnd(end);
        main.Seek(start);
        return true;
    }

    private EditorDocument? BranchEditTarget =>
        !_canvasOnly && _showBranchCanvas && _activeCanvasPane == CanvasPane.Branch ? _branchEditor : null;

    private void ExecuteTrackEdit(TrackEditCommand command)
    {
        if (BranchEditTarget is not { } branch)
        {
            switch (command)
            {
                case TrackEditCommand.Undo: CancelPropertyEdits(); Undo(); break;
                case TrackEditCommand.Redo: CancelPropertyEdits(); Redo(); break;
                case TrackEditCommand.Copy: CopySelection(false, false, false); break;
                case TrackEditCommand.Cut: CopySelection(false, false, true); break;
                case TrackEditCommand.Paste: PasteSelection(false, true); break;
                case TrackEditCommand.Delete: DeleteSelection(backwards: false); break;
            }
            return;
        }

        if (command is TrackEditCommand.Undo or TrackEditCommand.Redo)
        {
            CancelPropertyEdits();
            if (command == TrackEditCommand.Undo) branch.Undo(); else branch.Redo();
            ClampBranchSelection();
            return;
        }
        if (!_branchHasFloorSelection) return;

        var (first, last) = BranchFloorRange;
        switch (command)
        {
            case TrackEditCommand.Copy or TrackEditCommand.Cut:
                _decorationClipboard = null;
                _tileClipboard = branch.CopyTiles(first, last);
                if (command == TrackEditCommand.Cut) DeleteBranchRange(first, last);
                break;
            case TrackEditCommand.Paste:
                if (_tileClipboard is { } clipboard &&
                    branch.PasteTiles(_branchFloor, _branchFloor, clipboard, includeDecorations: true, _catalog) is int destination)
                    SelectBranchFloor(destination, false);
                break;
            case TrackEditCommand.Delete:
                DeleteBranchRange(first, last);
                break;
        }
    }

    private void SelectBranchFloor(int floor, bool extend)
    {
        if (_branchEditor is null)
            return;
        int? anchor = extend && _branchHasFloorSelection ? _branchRangeAnchor ?? _branchFloor : null;
        _branchFloor = Math.Clamp(floor, 0, _branchEditor.LastFloor);
        _branchHasFloorSelection = true;
        _branchRangeAnchor = anchor == _branchFloor ? null : anchor;
        _activeCanvasPane = CanvasPane.Branch;
        _branchExitFocusFloor = null;
        _branchSelectedFloor = -1;
    }

    private void InsertBranchTile(double angle)
    {
        if (_branchEditor is not { } editor || !_branchHasFloorSelection)
            return;
        if (angle != 999 && editor.IsTileBacktrack(_branchFloor, angle))
        {
            if (_branchFloor > 0) DeleteBranchRange(_branchFloor, _branchFloor);
            return;
        }
        if (!editor.CanInsertTiles(_branchFloor, [angle]))
            return;
        editor.InsertTiles(_branchFloor, [angle]);
        _branchFloor++;
        _branchRangeAnchor = null;
        _branchSelectedFloor = -1;
    }

    private void DeleteBranchRange(int first, int last)
    {
        if (_branchEditor is not { } editor || first < 1 || last < first)
            return;
        editor.DeleteTiles(first, last);
        _branchFloor = Math.Clamp(first - 1, 0, editor.LastFloor);
        _branchRangeAnchor = null;
        _branchHasFloorSelection = true;
        _branchSelectedFloor = -1;
    }

    private void ClampBranchSelection()
    {
        if (_branchEditor is not { } editor)
            return;
        _branchFloor = Math.Clamp(_branchFloor, 0, editor.LastFloor);
        if (_branchRangeAnchor is int anchor)
            _branchRangeAnchor = Math.Clamp(anchor, 0, editor.LastFloor);
        _branchSelectedFloor = -1;
    }
}
