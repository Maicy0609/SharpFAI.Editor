using ImGui4NET;
using SharpFAI.Player;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    // Background, normal and maximized views have separate native window IDs.
    // Temporary presentation changes must not overwrite the docked/floating placement.
    private static string WindowedCanvasWindow => (L.IsChinese ? "主画面" : "Main view") + "###main-canvas";
    private static string MaximizedCanvasWindow => (L.IsChinese ? "主画面" : "Main view") + "###main-canvas-maximized";
    private bool? _pendingWindowedCanvas, _pendingCanvasMaximized, _placeMainCanvasDocked;
    private bool _focusMainCanvas;
    private ImVec2? _mainCanvasResizeTarget;
    private ImVec2 _mainCanvasResizeStartSize;
    private uint _mainCanvasInputWindowId;
    private ImVec2 _mainCanvasContentMin, _mainCanvasContentMax, _mainCanvasResizeMin, _mainCanvasResizeMax;
    private bool MainCanvasIsBackground => _glassDrawingCanvas && !_glassPreferences.WindowedCanvas;

    private void SetMainCanvasWindowed(bool enabled) => _pendingWindowedCanvas = enabled;
    private void SetMainCanvasMaximized(bool enabled) => _pendingCanvasMaximized = enabled;

    private void PlaceMainCanvas(bool docked)
    {
        _pendingWindowedCanvas = true;
        _pendingCanvasMaximized = false;
        _placeMainCanvasDocked = docked;
    }

    private void ApplyMainCanvasPresentation()
    {
        _mainCanvasResizeMin = _mainCanvasResizeMax = default;
        if (_pendingWindowedCanvas is null && _pendingCanvasMaximized is null)
            return;
        bool windowed = _pendingWindowedCanvas ?? _glassPreferences.WindowedCanvas;
        bool maximized = windowed && (_pendingCanvasMaximized ?? _glassPreferences.CanvasMaximized);
        if (!windowed) _placeMainCanvasDocked = null;
        _pendingWindowedCanvas = _pendingCanvasMaximized = null;
        FinishNumericEdit();
        ResetCanvasGesture();
        ResetSceneGesture();
        ReleasePlaybackInput();
#if ANDROID
        CancelAndroidManualTouches();
#endif
        ImGui.ClearActiveID();
        _restoringEditViewport = _playbackView == PlaybackView.Edit;
        _focusMainCanvas = true;
        _mainCanvasResizeTarget = null;
        _glassPreferences = _glassPreferences with { WindowedCanvas = windowed, CanvasMaximized = maximized };
        SaveGlassWorkspace();
    }

    private void DrawMainCanvasMenu()
    {
        if (ImGui.BeginMenu((L.IsChinese ? "主画面" : "Main view") + "###main-canvas-menu") == 0) return;
        if (ImGui.MenuItem(L.IsChinese ? "背景模式（默认）" : "Background (default)", null,
                (byte)(_glassPreferences.WindowedCanvas ? 0 : 1)) != 0)
            SetMainCanvasWindowed(false);
        if (ImGui.MenuItem(L.IsChinese ? "窗口模式" : "Windowed", null,
                (byte)(_glassPreferences.WindowedCanvas ? 1 : 0)) != 0)
            SetMainCanvasWindowed(true);
        if (_glassPreferences.WindowedCanvas)
        {
            ImGui.Separator();
            if (ImGui.MenuItem(L.IsChinese ? "放大主画面" : "Maximize main view", null,
                    (byte)(_glassPreferences.CanvasMaximized ? 1 : 0)) != 0)
                SetMainCanvasMaximized(!_glassPreferences.CanvasMaximized);
            if (ImGui.MenuItem(L.IsChinese ? "停靠到中央" : "Dock in center", null, 0,
                    (byte)(_glassPreferences.LockLayout ? 0 : 1)) != 0) PlaceMainCanvas(true);
            if (ImGui.MenuItem(L.IsChinese ? "浮动窗口" : "Float window", null, 0,
                    (byte)(_glassPreferences.LockLayout ? 0 : 1)) != 0) PlaceMainCanvas(false);
        }
        ImGui.EndMenu();
    }

    private void DrawWindowedMainCanvas()
    {
        var viewport = ImGui.GetMainViewport();
        var bounds = GlassBounds;
        ImVec2 position = WidgetDraw.V2(viewport->Pos.x + bounds.Margin, viewport->Pos.y + bounds.ContentTop);
        ImVec2 available = WidgetDraw.V2(bounds.ContentWidth, bounds.ContentHeight);
        bool maximized = _glassPreferences.CanvasMaximized;
        bool touch = (ImGui.GetIO()->ConfigFlags & (int)ImGuiConfigFlags.ImGuiConfigFlags_IsTouchScreen) != 0;
        string title = maximized ? MaximizedCanvasWindow : WindowedCanvasWindow;
        using var theme = WindowThemeRuntime.Push(title, "canvas");
        if (maximized)
        {
            ImGui.SetNextWindowPos(position, (int)ImGuiCond.ImGuiCond_Always, default);
            ImGui.SetNextWindowSize(available, (int)ImGuiCond.ImGuiCond_Always);
        }
        else
        {
            var root = ImGui.DockBuilderGetNode(EditorDockspaceId);
            uint center = root == null ? 0 : root->CentralNode == null ? root->ID : root->CentralNode->ID;
            bool firstUse = ImGui.FindWindowByName(title) == null &&
                ImGui.FindWindowSettingsByID(ImGui.ImHashStr(title, 0, 0)) == null;
            if ((_placeMainCanvasDocked == true || firstUse && _placeMainCanvasDocked is null) && center != 0)
                ImGui.SetNextWindowDockID(center, (int)ImGuiCond.ImGuiCond_Always);
            else if (_placeMainCanvasDocked == false)
            {
                ImGui.SetNextWindowDockID(0, (int)ImGuiCond.ImGuiCond_Always);
                ImGui.SetNextWindowPos(WidgetDraw.V2(position.x + available.x * .15f, position.y + available.y * .1f),
                    (int)ImGuiCond.ImGuiCond_Always, default);
                ImGui.SetNextWindowSize(WidgetDraw.V2(available.x * .7f, available.y * .8f), (int)ImGuiCond.ImGuiCond_Always);
            }
            else
                FitFloatingMainCanvas(title, position, available);
            _placeMainCanvasDocked = null;
        }
        if (_focusMainCanvas)
        {
            ImGui.SetNextWindowFocus();
            _focusMainCanvas = false;
        }
        int flags = (int)(ImGuiWindowFlags.ImGuiWindowFlags_MenuBar |
            ImGuiWindowFlags.ImGuiWindowFlags_NoCollapse | ImGuiWindowFlags.ImGuiWindowFlags_NoScrollbar |
            ImGuiWindowFlags.ImGuiWindowFlags_NoScrollWithMouse);
        if (maximized)
            flags |= (int)(ImGuiWindowFlags.ImGuiWindowFlags_NoDocking | ImGuiWindowFlags.ImGuiWindowFlags_NoMove |
                ImGuiWindowFlags.ImGuiWindowFlags_NoResize | ImGuiWindowFlags.ImGuiWindowFlags_NoSavedSettings);
        else if (_glassPreferences.LockLayout)
            flags |= (int)(ImGuiWindowFlags.ImGuiWindowFlags_NoMove | ImGuiWindowFlags.ImGuiWindowFlags_NoResize);
        // The canvas can cover tool windows. Keep its surface and caption opaque
        // so controls underneath cannot show through the title and menu bars.
        ImGui.SetNextWindowBgAlpha(_uiTheme.Settings.Colors.ContainsKey("WindowBg")
            ? _uiTheme.Color(ImGuiCol.ImGuiCol_WindowBg).w : 1);
        var titleColor = _uiTheme.Color(ImGuiCol.ImGuiCol_TitleBg);
        var activeTitleColor = _uiTheme.Color(ImGuiCol.ImGuiCol_TitleBgActive);
        if (!_uiTheme.Settings.Colors.ContainsKey("TitleBg")) titleColor.w = 1;
        if (!_uiTheme.Settings.Colors.ContainsKey("TitleBgActive")) activeTitleColor.w = 1;
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_TitleBg, titleColor);
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_TitleBgActive, activeTitleColor);
        float padding = _uiTheme.Metric("CanvasPadding") * _uiScale;
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_WindowPadding, WidgetDraw.V2(padding, padding));
        if (touch)
            ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_FramePadding,
                WidgetDraw.V2(_uiTheme.Size("FramePaddingX", 8 * _uiScale), _uiTheme.Size("FramePaddingY", 7 * _uiScale)));
        bool open = true;
        bool visible = ImGui.Begin(title, ref open, flags) != 0;
        if (visible)
        {
            WindowThemeRuntime.DrawBackground();
            if (maximized) ImGui.BringWindowToDisplayFront(ImGui.GetCurrentContext()->CurrentWindow);
            DrawMainCanvasControls(maximized);
            bool resizeHandle = touch && !maximized && !_glassPreferences.LockLayout &&
                ImGui.GetCurrentContext()->CurrentWindow->DockId == 0;
            // Register the handle before the scene image so it owns overlapping presses.
            if (resizeHandle) RegisterMainCanvasResizeHandle();
            _glassDrawingCanvas = true;
            try
            {
                ApplySpeedWheel();
                if (ImGui.IsWindowFocused((int)ImGuiFocusedFlags.ImGuiFocusedFlags_ChildWindows) != 0)
                    _activeCanvasPane = CanvasPane.Main;
                if (_playbackView == PlaybackView.Edit) DrawEditCanvas();
                else DrawPlaybackCanvas();
            }
            finally { _glassDrawingCanvas = false; }
            if (resizeHandle) DrawMainCanvasResizeHandle();
        }
        ImGui.End();
        if (touch) ImGui.PopStyleVar();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
        // All following glass panels must reference the current target, especially
        // when a resize replaced the texture. The scene itself is rendered only once.
        UpdateGlassBackdrop();
        if (!open) SetMainCanvasWindowed(false);
    }

    private void DrawMainCanvasControls(bool maximized)
    {
        if (ImGui.BeginMenuBar() == 0) return;
        if (!maximized)
        {
            ImGui.BeginDisabled((byte)(_glassPreferences.LockLayout ? 1 : 0));
            bool docked = ImGui.GetCurrentContext()->CurrentWindow->DockId != 0;
            if (ImGui.MenuItem((docked ? L.IsChinese ? "浮动" : "Float" : L.IsChinese ? "停靠" : "Dock") + "###canvas-placement") != 0)
                PlaceMainCanvas(!docked);
            ImGui.EndDisabled();
        }
        if (ImGui.MenuItem((maximized ? L.IsChinese ? "还原" : "Restore" : L.IsChinese ? "放大" : "Maximize") + "###canvas-maximize") != 0)
            SetMainCanvasMaximized(!maximized);
        ImGui.EndMenuBar();
    }

    private void FitFloatingMainCanvas(string title, ImVec2 origin, ImVec2 available)
    {
        var previous = ImGui.FindWindowByName(title);
        if (previous == null || previous->DockId != 0) return;
        ImVec2 desired = _mainCanvasResizeTarget ?? previous->SizeFull;
        _mainCanvasResizeTarget = null;
        ImVec2 size = WidgetDraw.V2(Math.Clamp(desired.x, Math.Min(280 * _uiScale, available.x), available.x),
            Math.Clamp(desired.y, Math.Min(180 * _uiScale, available.y), available.y));
        ImVec2 position = WidgetDraw.V2(Math.Clamp(previous->Pos.x, origin.x, origin.x + available.x - size.x),
            Math.Clamp(previous->Pos.y, origin.y, origin.y + available.y - size.y));
        if (size.x != previous->SizeFull.x || size.y != previous->SizeFull.y)
            ImGui.SetNextWindowSize(size, (int)ImGuiCond.ImGuiCond_Always);
        if (position.x != previous->Pos.x || position.y != previous->Pos.y)
            ImGui.SetNextWindowPos(position, (int)ImGuiCond.ImGuiCond_Always, default);
    }

    private void RegisterMainCanvasResizeHandle()
    {
        var window = ImGui.GetCurrentContext()->CurrentWindow;
        float grip = _uiTheme.Metric("TouchResizeSize") * _uiScale;
        ImVec2 cursor = ImGui.GetCursorScreenPos();
        _mainCanvasResizeMax = WidgetDraw.V2(window->Pos.x + window->Size.x - 2, window->Pos.y + window->Size.y - 2);
        _mainCanvasResizeMin = WidgetDraw.V2(_mainCanvasResizeMax.x - grip, _mainCanvasResizeMax.y - grip);
        ImGui.SetCursorScreenPos(_mainCanvasResizeMin);
        ImGui.InvisibleButton("##main-canvas-touch-resize", WidgetDraw.V2(grip, grip));
        if (ImGui.IsItemActivated() != 0) _mainCanvasResizeStartSize = window->SizeFull;
        if (ImGui.IsItemActive() != 0)
        {
            ImVec2 delta = ImGui.GetMouseDragDelta(0, 0);
            _mainCanvasResizeTarget = WidgetDraw.V2(_mainCanvasResizeStartSize.x + delta.x, _mainCanvasResizeStartSize.y + delta.y);
        }
        ImGui.SetCursorScreenPos(cursor);
    }

    private void DrawMainCanvasResizeHandle()
    {
        var draw = ImGui.GetWindowDrawList();
        uint color = WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_TextDisabled);
        for (int line = 1; line <= 3; line++)
        {
            float inset = (4 + line * 4) * _uiScale;
            ImDrawList.AddLine(draw, WidgetDraw.V2(_mainCanvasResizeMax.x - inset, _mainCanvasResizeMax.y - 4 * _uiScale),
                WidgetDraw.V2(_mainCanvasResizeMax.x - 4 * _uiScale, _mainCanvasResizeMax.y - inset), color, 2);
        }
    }
}
