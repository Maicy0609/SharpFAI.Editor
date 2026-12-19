using ImGui4NET;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Storage;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player;
using static SharpFAI.Editor.Widgets.EditorControls;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private readonly GlassWorkspaceStore _glassStore = new(Path.Combine(EditorFileStorage.DataDirectory, "glass-workspace.json"));
    private readonly GlassBackdropRenderer _glassBackdrop = new();
    private readonly HashSet<uint> _glassBackdropWindows = [];
    private readonly Dictionary<uint, GlassSurfaceMotion> _glassSurfaceMotion = [];
    private GlassWorkspacePreferences _glassPreferences = new();
    private bool _glassDrawingCanvas, _glassPlacePanels, _glassFitPanels;
    private (float Width, float Height, float Scale) _glassLastViewport;
    private float _glassPanelOpacity = .62f;
    private bool _glassCompactMenu;
    private int _glassControlsMode;
    private float _glassControlsWidth;
    private static float GlassMenuBaseFontSize => ImGui.GetIO()->FontDefault->LegacySize * 1.08f;
    private GlassWorkspaceBounds GlassBounds
    {
        get
        {
            var viewport = ImGui.GetMainViewport();
            var style = ImGui.GetStyle();
            float menuFontSize = GlassMenuBaseFontSize * style->FontScaleMain * style->FontScaleDpi;
            return new(viewport->Size.x, viewport->Size.y, _uiScale, menuFontSize, _uiTheme);
        }
    }

    private void LoadGlassWorkspace()
    {
        _glassPreferences = _glassStore.Load();
        if (_glassPreferences.LayoutRevision >= GlassWorkspacePreferences.CurrentLayoutRevision) return;
        // Both the old main editor and early Glass builds used different defaults.
        // Initialize the current dock tree once, then retain subsequent user layouts.
        _resetLayout = _showSettings = _showDecorations = _showInspector = _showPalette = _showTimeline = true;
        _restoreLayoutDocks = false;
        _glassPreferences = _glassPreferences with
        {
            Docked = true,
            LayoutRevision = GlassWorkspacePreferences.CurrentLayoutRevision,
        };
        SaveGlassWorkspace();
    }
    private void SaveGlassWorkspace() => _glassStore.Save(_glassPreferences);

    private void BeginGlassFrame()
    {
        ApplyMainCanvasPresentation();
        _mainCanvasInputWindowId = 0;
        _playbackHovered = false;
        _glassBackdropWindows.Clear();
        var bounds = GlassBounds;
        var size = (bounds.Width, bounds.Height, bounds.Scale);
        _glassFitPanels = !_glassPreferences.Docked && _glassLastViewport.Width > 0 && _glassLastViewport != size;
        _glassLastViewport = size;
        float targetOpacity = _glassPreferences.DimDuringPlayback && _playback?.IsPlaying == true
            ? Math.Min(.28f, _glassPreferences.Opacity) : _glassPreferences.Opacity;
        _glassPanelOpacity = UiMotion.Approach(_glassPanelOpacity, targetOpacity, ImGui.GetIO()->DeltaTime, 14);
        var colors = (ImVec4*)&ImGui.GetStyle()->Colors;
        var windowColor = _uiTheme.Color(ImGuiCol.ImGuiCol_WindowBg);
        windowColor.w = Math.Clamp(windowColor.w * _glassPanelOpacity / .62f, 0, 1);
        colors[(int)ImGuiCol.ImGuiCol_WindowBg] = windowColor;
        ImGui.GetIO()->ConfigWindowsMoveFromTitleBarOnly = 1;
    }

    private static void ApplyGlassTheme(ImGuiStyle* style)
    {
        style->WindowRounding = 14;
        style->ChildRounding = 8;
        style->PopupRounding = 12;
        style->FrameRounding = 8;
        style->TabRounding = 8;
        style->WindowBorderSize = 1;
        style->ChildBorderSize = 0;
        style->FrameBorderSize = 1;
        style->WindowPadding = WidgetDraw.V2(12, 10);
        style->FramePadding = WidgetDraw.V2(8, 5);
        style->ItemSpacing = WidgetDraw.V2(7, 7);
        style->DockingSeparatorSize = 4;
        style->TabBarBorderSize = 0;
        var colors = (ImVec4*)&style->Colors;
        void Set(ImGuiCol index, uint rgb, float alpha = 1)
            => colors[(int)index] = WidgetDraw.V4(((rgb >> 16) & 255) / 255f,
                ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha);
        Set(ImGuiCol.ImGuiCol_WindowBg, 0x0F1522, .62f);
        Set(ImGuiCol.ImGuiCol_ChildBg, 0, 0);
        Set(ImGuiCol.ImGuiCol_PopupBg, 0x0F1522, .97f);
        Set(ImGuiCol.ImGuiCol_MenuBarBg, 0, 0);
        Set(ImGuiCol.ImGuiCol_DockingEmptyBg, 0, 0);
        Set(ImGuiCol.ImGuiCol_Border, 0xFFFFFF, .11f);
        Set(ImGuiCol.ImGuiCol_BorderShadow, 0, .16f);
        Set(ImGuiCol.ImGuiCol_Text, 0xE2E8F0);
        Set(ImGuiCol.ImGuiCol_TextDisabled, 0x94A3B8);
        Set(ImGuiCol.ImGuiCol_TitleBg, 0x0F1522, .62f);
        Set(ImGuiCol.ImGuiCol_TitleBgActive, 0x1E293B, .72f);
        Set(ImGuiCol.ImGuiCol_TitleBgCollapsed, 0x0F1522, .7f);
        Set(ImGuiCol.ImGuiCol_FrameBg, 0x060A12, .48f);
        Set(ImGuiCol.ImGuiCol_FrameBgHovered, 0x203859, .8f);
        Set(ImGuiCol.ImGuiCol_FrameBgActive, 0x244C83, .8f);
        Set(ImGuiCol.ImGuiCol_Button, 0xFFFFFF, .06f);
        Set(ImGuiCol.ImGuiCol_ButtonHovered, 0xFFFFFF, .13f);
        Set(ImGuiCol.ImGuiCol_ButtonActive, 0x3B82F6, .75f);
        Set(ImGuiCol.ImGuiCol_Header, 0x3B82F6, .32f);
        Set(ImGuiCol.ImGuiCol_HeaderHovered, 0x3B82F6, .45f);
        Set(ImGuiCol.ImGuiCol_HeaderActive, 0x3B82F6, .65f);
        Set(ImGuiCol.ImGuiCol_Tab, 0x0F1522, .62f);
        Set(ImGuiCol.ImGuiCol_TabHovered, 0x3B82F6, .45f);
        Set(ImGuiCol.ImGuiCol_TabSelected, 0x3B82F6, .3f);
        Set(ImGuiCol.ImGuiCol_TabDimmed, 0x0F1522, .62f);
        Set(ImGuiCol.ImGuiCol_TabDimmedSelected, 0x3B82F6, .23f);
        Set(ImGuiCol.ImGuiCol_TabSelectedOverline, 0x60A5FA);
        Set(ImGuiCol.ImGuiCol_TabDimmedSelectedOverline, 0x60A5FA, .5f);
        Set(ImGuiCol.ImGuiCol_CheckMark, 0x60A5FA);
        Set(ImGuiCol.ImGuiCol_SliderGrab, 0x60A5FA);
        Set(ImGuiCol.ImGuiCol_SliderGrabActive, 0x93C5FD);
        Set(ImGuiCol.ImGuiCol_Separator, 0xFFFFFF, .1f);
        Set(ImGuiCol.ImGuiCol_SeparatorHovered, 0x60A5FA, .65f);
        Set(ImGuiCol.ImGuiCol_SeparatorActive, 0x60A5FA);
        Set(ImGuiCol.ImGuiCol_ScrollbarBg, 0, 0);
        Set(ImGuiCol.ImGuiCol_ScrollbarGrab, 0xFFFFFF, .16f);
        Set(ImGuiCol.ImGuiCol_ScrollbarGrabHovered, 0xFFFFFF, .28f);
        Set(ImGuiCol.ImGuiCol_ScrollbarGrabActive, 0x60A5FA, .6f);
        Set(ImGuiCol.ImGuiCol_TableHeaderBg, 0xFFFFFF, .04f);
        Set(ImGuiCol.ImGuiCol_TableBorderLight, 0xFFFFFF, .06f);
        Set(ImGuiCol.ImGuiCol_TableBorderStrong, 0xFFFFFF, .1f);
        Set(ImGuiCol.ImGuiCol_DockingPreview, 0x3B82F6, .4f);
        Set(ImGuiCol.ImGuiCol_PlotLines, 0x60A5FA);
        Set(ImGuiCol.ImGuiCol_NavCursor, 0x60A5FA);
    }

    private void UpdateGlassBackdrop()
    {
        if (!_playbackFrameAvailable) return;
        _glassBackdrop.Update(_playbackTexture, _playbackWidth, _playbackHeight,
            _glassPreferences.Blur * ImGui.GetIO()->DisplayFramebufferScale.x);
    }

    private void DrawGlassSettingsBackdrop() => DrawGlassPanelBackdrop(_uiTheme.Settings.Preset switch
    {
        "Light" => Math.Max(.92f, _glassPreferences.Opacity),
        "HighContrast" => 1,
        _ => _glassPreferences.Opacity,
    }, overlay: true);

    private uint GlassSurfaceColor(float opacity)
    {
        if (WindowThemeRuntime.ActiveAppearance?.Colors.TryGetValue("WindowBg", out string? value) != true ||
            !ApplicationThemeColors.TryParse(value, out var color)) return _uiTheme.Packed("GlassTint", opacity);
        color.w *= opacity * ImGui.GetStyle()->Alpha;
        return ImGui.ColorConvertFloat4ToU32(in color);
    }

    private void DrawGlassPanelBackdrop(float? opacity = null, bool overlay = false, ImVec4? backgroundOverlay = null)
    {
        var window = ImGui.GetCurrentContext()->CurrentWindow;
        var node = window->DockNode;
        uint id = node == null ? window->ID : node->ID;
        if (!_glassBackdropWindows.Add(id)) return;
        var min = node == null ? window->Pos : node->Pos;
        var size = node == null ? window->Size : node->Size;
        var max = WidgetDraw.V2(min.x + size.x, min.y + size.y);
        var viewport = ImGui.GetMainViewport();
        // Windowed scene images are on native window draw lists. Paint other panel
        // bodies in the same window stack so floating tools still cover the scene.
        bool inWindow = !overlay && _glassPreferences.WindowedCanvas;
        var draw = overlay || inWindow ? ImGui.GetWindowDrawList() : ImGui.GetBackgroundDrawList(viewport);
        if (inWindow)
        {
            bool capsule = node == null && (window->Flags & (int)ImGuiWindowFlags.ImGuiWindowFlags_NoTitleBar) != 0;
            if (capsule)
                ImDrawList.PushClipRect(draw, viewport->Pos,
                    WidgetDraw.V2(viewport->Pos.x + viewport->Size.x, viewport->Pos.y + viewport->Size.y), 0);
            else
                ImDrawList.PushClipRect(draw, window->InnerClipRect.Min, window->InnerClipRect.Max, 1);
        }
        // Modal surfaces must cover the dock panels and dim layer. Their shadow
        // also needs to extend beyond the popup's normal content clip rectangle.
        if (overlay)
            ImDrawList.PushClipRect(draw, viewport->Pos,
                WidgetDraw.V2(viewport->Pos.x + viewport->Size.x, viewport->Pos.y + viewport->Size.y), 0);
        var mouse = ImGui.GetIO()->MousePos;
        bool hovered = mouse.x >= min.x && mouse.x < max.x && mouse.y >= min.y && mouse.y < max.y;
        if (!_glassSurfaceMotion.TryGetValue(id, out GlassSurfaceMotion? motion))
            _glassSurfaceMotion.Add(id, motion = new());
        motion.Update(ImGui.GetFrameCount(), hovered, ImGui.GetIO()->DeltaTime);
        float reveal = motion.Visibility;
        float radius = ImGui.GetStyle()->WindowRounding;
        for (int i = 3; i > 0; i--)
            ImDrawList.AddRectFilled(draw, WidgetDraw.V2(min.x - i * 2, min.y - i + 3),
                WidgetDraw.V2(max.x + i * 2, max.y + i * 2 + 3), _uiTheme.Packed("GlassShadow", (12 + i * 3) / 255f * reveal), radius + i * 2);
        if (_glassBackdrop.Texture != 0 && (!_glassPreferences.WindowedCanvas || _mainCanvasInputWindowId != 0))
        {
            var sampleOrigin = _glassPreferences.WindowedCanvas ? _mainCanvasContentMin : viewport->Pos;
            var sampleSize = _glassPreferences.WindowedCanvas
                ? WidgetDraw.V2(Math.Max(1, _mainCanvasContentMax.x - sampleOrigin.x),
                    Math.Max(1, _mainCanvasContentMax.y - sampleOrigin.y)) : viewport->Size;
            var uv0 = WidgetDraw.V2((min.x - sampleOrigin.x) / sampleSize.x,
                1 - (min.y - sampleOrigin.y) / sampleSize.y);
            var uv1 = WidgetDraw.V2((max.x - sampleOrigin.x) / sampleSize.x,
                1 - (max.y - sampleOrigin.y) / sampleSize.y);
            // Sample only where the actual scene lies, rather than stretching the
            // window's texture across unrelated panels or repeating it outside the view.
            if (_glassPreferences.WindowedCanvas)
                ImDrawList.PushClipRect(draw, _mainCanvasContentMin, _mainCanvasContentMax, 1);
            ImDrawList.AddImageRounded(draw, new ImTextureRef { _TexID = (uint)_glassBackdrop.Texture },
                min, max, uv0, uv1, WidgetDraw.WithAlpha(uint.MaxValue, reveal), radius, 0);
            if (_glassPreferences.WindowedCanvas) ImDrawList.PopClipRect(draw);
        }
        float alpha = (opacity ?? (_glassPanelOpacity +
            (_glassPreferences.Opacity - _glassPanelOpacity) * motion.Hover)) * reveal;
        ImDrawList.AddRectFilled(draw, min, max,
            GlassSurfaceColor(alpha), radius);
        if (backgroundOverlay is { } background)
        {
            background.w *= reveal * ImGui.GetStyle()->Alpha;
            ImDrawList.AddRectFilled(draw, min, max, ImGui.ColorConvertFloat4ToU32(in background), radius);
        }
        var border = _uiTheme.Custom("GlassBorder");
        var hoveredBorder = _uiTheme.Custom("GlassBorderHovered");
        var borderColor = WidgetDraw.V4(border.x + (hoveredBorder.x - border.x) * motion.Hover,
            border.y + (hoveredBorder.y - border.y) * motion.Hover,
            border.z + (hoveredBorder.z - border.z) * motion.Hover,
            (border.w + (hoveredBorder.w - border.w) * motion.Hover) * reveal);
        if (ImGui.GetStyle()->WindowBorderSize > 0)
            ImDrawList.AddRect(draw, min, max,
                ImGui.ColorConvertFloat4ToU32(in borderColor), radius, ImGui.GetStyle()->WindowBorderSize);
        ImDrawList.AddLine(draw, WidgetDraw.V2(min.x + radius, min.y),
            WidgetDraw.V2(max.x - radius, min.y), _uiTheme.Packed("GlassHighlight", reveal), ImGui.GetStyle()->SeparatorSize);
        if (overlay) ImDrawList.PopClipRect(draw);
        if (inWindow) ImDrawList.PopClipRect(draw);
    }

    private void PrepareGlassPanel(string title)
    {
        var previous = ImGui.FindWindowByName(title);
        if (!_glassPreferences.Docked && (_glassPlacePanels ||
            _glassFitPanels && previous != null && previous->DockId == 0))
        {
            var b = GlassBounds;
            var origin = ImGui.GetMainViewport()->Pos;
            if (title == InspectorWindow)
            {
                ImGui.SetNextWindowDockID(0, (int)ImGuiCond.ImGuiCond_Always);
                ImGui.SetNextWindowPos(WidgetDraw.V2(origin.x + b.Width - b.Margin - b.RightWidth,
                    origin.y + b.ContentTop), (int)ImGuiCond.ImGuiCond_Always, default);
                ImGui.SetNextWindowSize(WidgetDraw.V2(b.RightWidth, b.SideHeight), (int)ImGuiCond.ImGuiCond_Always);
            }
            else if (title == PaletteWindow)
            {
                ImGui.SetNextWindowDockID(0, (int)ImGuiCond.ImGuiCond_Always);
                ImGui.SetNextWindowPos(WidgetDraw.V2(origin.x + b.Margin, origin.y + b.Height - b.Margin - b.FooterHeight),
                    (int)ImGuiCond.ImGuiCond_Always, default);
                ImGui.SetNextWindowSize(WidgetDraw.V2(b.ContentWidth, b.FooterHeight), (int)ImGuiCond.ImGuiCond_Always);
            }
        }
        var mouse = ImGui.GetIO()->MousePos;
        bool hovered = previous != null && mouse.x >= previous->Pos.x && mouse.y >= previous->Pos.y &&
            mouse.x < previous->Pos.x + previous->Size.x && mouse.y < previous->Pos.y + previous->Size.y;
        ImGui.SetNextWindowBgAlpha(hovered ? _glassPreferences.Opacity : _glassPanelOpacity);
    }

    private void DrawGlassDockspace()
    {
        var viewport = ImGui.GetMainViewport();
        var b = GlassBounds;
        if (_glassPreferences.WindowedCanvas)
            ImDrawList.AddRectFilled(ImGui.GetBackgroundDrawList(viewport), viewport->Pos,
                WidgetDraw.V2(viewport->Pos.x + viewport->Size.x, viewport->Pos.y + viewport->Size.y),
                _uiTheme.Packed("WorkspaceBackground"));
        // An empty dockspace can be omitted when ImGui restores a floating workspace.
        // Let DockSpace recreate that host without replacing the saved panel layout.
        if (_resetLayout) ResetDockspace(EditorDockspaceId, viewport);
        ImGui.SetNextWindowPos(WidgetDraw.V2(viewport->Pos.x + b.Margin, viewport->Pos.y + b.ContentTop),
            (int)ImGuiCond.ImGuiCond_Always, default);
        ImGui.SetNextWindowSize(WidgetDraw.V2(b.ContentWidth, b.ContentHeight), (int)ImGuiCond.ImGuiCond_Always);
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_WindowPadding, default(ImVec2));
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_WindowBorderSize, 0f);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.ImGuiWindowFlags_NoDecoration |
            ImGuiWindowFlags.ImGuiWindowFlags_NoDocking | ImGuiWindowFlags.ImGuiWindowFlags_NoMove |
            ImGuiWindowFlags.ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags.ImGuiWindowFlags_NoBackground |
            ImGuiWindowFlags.ImGuiWindowFlags_NoBringToFrontOnFocus | ImGuiWindowFlags.ImGuiWindowFlags_NoNavFocus;
        bool open = true;
        ImGui.Begin("###glass-dock-host", ref open, (int)flags);
        var dockFlags = GlassDockLayout.CanvasFlags(_glassPreferences.WindowedCanvas);
        if (_glassPreferences.LockLayout)
            dockFlags |= ImGuiDockNodeFlags.ImGuiDockNodeFlags_NoUndocking | ImGuiDockNodeFlags.ImGuiDockNodeFlags_NoResize;
        // Each panel paints its own rounded glass background. An opaque root fill
        // would cover those corners where the thin splitters meet.
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_WindowBg, default(ImVec4));
        ImGui.DockSpace(EditorDockspaceId, default, (int)dockFlags, null);
        ImGui.PopStyleColor();
        if (_restoreLayoutDocks)
        {
            var root = ImGui.DockBuilderGetNode(EditorDockspaceId);
            if (root != null) RestoreDockspaceSlots(root);
        }
        var floating = ImGui.DockBuilderGetNode(GlassDockLayout.FloatingLeftId);
        if (floating != null)
        {
            if (_glassFitPanels && floating->ParentNode == null)
            {
                ImGui.DockBuilderSetNodePos(floating->ID, WidgetDraw.V2(viewport->Pos.x + b.Margin, viewport->Pos.y + b.ContentTop));
                ImGui.DockBuilderSetNodeSize(floating->ID, WidgetDraw.V2(b.LeftWidth, b.SideHeight));
            }
            const int lockedFlags = (int)(ImGuiDockNodeFlags.ImGuiDockNodeFlags_NoUndocking | ImGuiDockNodeFlags.ImGuiDockNodeFlags_NoResize);
            if (_glassPreferences.LockLayout) floating->LocalFlags |= lockedFlags;
            else floating->LocalFlags &= ~lockedFlags;
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    private bool BeginGlassMenu()
    {
        var b = GlassBounds;
        var origin = ImGui.GetMainViewport()->Pos;
        // PushFont takes a base size; ImGui applies FontScaleMain itself.
        ImGui.PushFont(ImGui.GetIO()->FontDefault, GlassMenuBaseFontSize);
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_FramePadding,
            WidgetDraw.V2(_uiTheme.Size("FramePaddingX", 6 * _uiScale), _uiTheme.Size("FramePaddingY", 4 * _uiScale)));
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_WindowRounding, _uiTheme.Metric("MenuRounding") * _uiScale);
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_ItemSpacing,
            WidgetDraw.V2(_uiTheme.Size("ItemSpacingX", 6 * _uiScale), _uiTheme.Size("ItemSpacingY", 6 * _uiScale)));
        MeasureGlassControls(Math.Max(72 * _uiScale, b.ContentWidth * .5f - 86 * _uiScale));
        float MenuWidth(string label) => ImGui.CalcTextSize(label).x + 2 * ImGui.GetStyle()->ItemSpacing.x;
        float menuWidth = new[] { "MenuFile", "MenuEdit", "MenuView", "Chart", "MenuRender", "MenuTools", "MenuHelp" }
            .Sum(key => MenuWidth(L.T(key))) + MenuWidth(L.IsChinese ? "设置" : "Settings");
        if (_modUi is not null) menuWidth += 140 * _uiScale;
        _glassCompactMenu = menuWidth + 86 * _uiScale > b.ContentWidth * .5f;
        // Paint the menu color over the entire rounded capsule. The native bar
        // otherwise paints a shorter square strip before we center the controls.
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_MenuBarBg, default(ImVec4));
        // The capsule already has an outline; omit the native menu bar's interior dividing line.
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_Separator, default(ImVec4));
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_Border, default(ImVec4));
        // The header is a single control row, not a resizable panel. Android's
        // density-scaled panel minimum must not enlarge it beyond the dock inset.
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_WindowMinSize, WidgetDraw.V2(1, 1));
        BeginGlassCapsule("###glass-menu", WidgetDraw.V2(origin.x + b.Margin, origin.y + b.Margin),
            WidgetDraw.V2(b.ContentWidth, b.HeaderHeight), ImGuiWindowFlags.ImGuiWindowFlags_MenuBar);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(3);
        // This window only contains a menu bar. Use the full capsule for clipping and
        // popup placement, with the control row centered inside its existing height.
        var menu = ImGui.GetCurrentContext()->CurrentWindow;
        menu->MenuBarHeight = menu->Size.y;
        menu->DC.MenuBarOffset.y = Math.Max(0, (menu->Size.y - ImGui.GetFrameHeight()) * .5f);
        if (ImGui.BeginMenuBar() != 0) return true;
        ImGui.End();
        ImGui.PopStyleVar(3);
        ImGui.PopFont();
        return false;
    }

    private static void EndGlassMenu()
    {
        ImGui.EndMenuBar();
        ImGui.End();
        ImGui.PopStyleVar(3);
        ImGui.PopFont();
    }

    private void DrawGlassHeaderDetails()
    {
        float right = ImGui.GetWindowWidth() - ImGui.GetStyle()->WindowPadding.x;
        float center = ImGui.GetWindowWidth() * .5f;
        float titleLeft = ImGui.GetCursorPosX() + 14 * _uiScale;
        float titleRight = right - _glassControlsWidth - 14 * _uiScale;
        string? loadTime = _documentLoadSeconds > 0 ? L.F("LoadCompletedTime", _documentLoadSeconds) : null;
        float loadGap = 10 * _uiScale;
        float loadWidth = loadTime is null ? 0 : ImGui.CalcTextSize(loadTime).x + loadGap;
        bool showLoadTime = loadTime is not null && titleRight - center > loadWidth + 16 * _uiScale;
        if (showLoadTime) titleRight -= loadWidth;
        float available = 2 * Math.Max(0, Math.Min(center - titleLeft, titleRight - center));
        if (available > 32 * _uiScale)
        {
            string title = ChartFileName;
            string marker = UnsavedChartMarker;
            float markerWidth = ImGui.CalcTextSize(marker).x;
            if (ImGui.CalcTextSize(title).x + markerWidth > available)
            {
                float ellipsisWidth = ImGui.CalcTextSize("…").x;
                int[] boundaries = System.Globalization.StringInfo.ParseCombiningCharacters(title);
                int first = 0, last = boundaries.Length - 1, length = 0;
                while (first <= last)
                {
                    int middle = first + (last - first) / 2;
                    int end = boundaries[middle];
                    if (ImGui.CalcTextSize(title[..end]).x + ellipsisWidth + markerWidth <= available)
                    {
                        length = end;
                        first = middle + 1;
                    }
                    else last = middle - 1;
                }
                title = title[..length] + "…";
            }
            title += marker;
            float textWidth = ImGui.CalcTextSize(title).x;
            ImGui.SetCursorPosX(center - textWidth * .5f);
            WidgetDraw.TextDisabled(title);
            WidgetDraw.ItemTooltip((_document.Path ?? L.T("New")) + (loadTime is null ? "" : "\n" + loadTime));
            if (showLoadTime)
            {
                ImGui.SameLine(0, loadGap);
                WidgetDraw.TextDisabled(loadTime!);
            }
        }
    }

    private void BeginGlassCapsule(string name, ImVec2 position, ImVec2 size, ImGuiWindowFlags extra = 0,
        bool drawBackdrop = true)
    {
        ImGui.SetNextWindowPos(position, (int)ImGuiCond.ImGuiCond_Always, default);
        ImGui.SetNextWindowSize(size, (int)ImGuiCond.ImGuiCond_Always);
        ImGui.SetNextWindowBgAlpha(_glassPreferences.Opacity);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.ImGuiWindowFlags_NoDecoration |
            ImGuiWindowFlags.ImGuiWindowFlags_NoDocking | ImGuiWindowFlags.ImGuiWindowFlags_NoMove |
            ImGuiWindowFlags.ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags.ImGuiWindowFlags_NoScrollWithMouse |
            ImGuiWindowFlags.ImGuiWindowFlags_NoBackground;
        bool open = true;
        ImGui.Begin(name, ref open, (int)(flags | extra));
        if (drawBackdrop)
            DrawGlassPanelBackdrop(_glassPreferences.Opacity, backgroundOverlay:
                (extra & ImGuiWindowFlags.ImGuiWindowFlags_MenuBar) != 0 ? _uiTheme.Color(ImGuiCol.ImGuiCol_MenuBarBg) : null);
    }

    private void MeasureGlassControls(float available)
    {
        string previewLabel = L.T(_playbackView == PlaybackView.Edit ? "Preview" : "ReturnToEdit");
        string viewLabel = L.IsChinese ? "更多" : "More";
        float spacing = ImGui.GetStyle()->ItemSpacing.x;
        float zoomWidth = 80 * _uiScale;
        float fullWidth = ButtonWidth(previewLabel) + ButtonWidth(L.IsChinese ? "方向键" : "Guide") +
            ButtonWidth(L.IsChinese ? "锁定轨道" : "Lock") + ButtonWidth(L.T("Angle")) + zoomWidth + 4 * spacing;
        float compactWidth = ButtonWidth(previewLabel) + ButtonWidth(viewLabel) + zoomWidth + 2 * spacing;
        float fpsWidth = _applicationSettings.ShowFrameRate ? ImGui.CalcTextSize("999 FPS").x + 2 * spacing : 0;
        _glassControlsMode = fullWidth + fpsWidth <= available ? 0 : compactWidth + fpsWidth <= available ? 1 : 2;
        _glassControlsWidth = _glassControlsMode switch
        {
            0 => fullWidth,
            1 => compactWidth,
            _ => ButtonWidth(viewLabel),
        };
        // Frame rate is secondary status; keep it in the overflow when the view tools collapse.
        if (_glassControlsMode < 2) _glassControlsWidth += fpsWidth;
    }

    private void DrawGlassControls()
    {
        int mode = _glassControlsMode;
        float right = ImGui.GetWindowWidth() - ImGui.GetStyle()->WindowPadding.x;
        ImGui.SetCursorPosX(right - _glassControlsWidth);
        if (mode < 2) DrawGlassPreviewControl();
        if (mode == 0)
        {
            ImGui.SameLine();
            DrawGlassViewToggles();
        }
        else
        {
            if (mode == 1) ImGui.SameLine();
            if (AnimatedButton((L.IsChinese ? "更多" : "More") + "###glass-view-options"))
                ImGui.OpenPopup("##glass-view-options");
            if (ImGui.BeginPopup("##glass-view-options") != 0)
            {
                if (mode == 2) DrawGlassPreviewControl();
                DrawGlassViewOptions();
                if (mode == 2) DrawGlassZoomControl(140 * _uiScale);
                if (mode == 2 && _applicationSettings.ShowFrameRate)
                    WidgetDraw.TextDisabled(_menuBarFrameRate.Label);
                ImGui.EndPopup();
            }
        }
        if (mode < 2)
        {
            ImGui.SameLine();
            DrawGlassZoomControl(80 * _uiScale);
        }
        if (mode < 2 && _applicationSettings.ShowFrameRate)
        {
            ImGui.SameLine(0, 2 * ImGui.GetStyle()->ItemSpacing.x);
            ImGui.AlignTextToFramePadding();
            WidgetDraw.TextDisabled(_menuBarFrameRate.Label);
        }
    }

    private void DrawGlassPreviewControl()
    {
        bool preview = !_tilesOnly;
        if (_playbackView == PlaybackView.Edit)
        {
            if (EditorControls.Toggle(L.T("Preview") + "###glass-preview", ref preview))
            {
                _tilesOnly = !preview;
                ResetCanvasGesture();
            }
        }
        else if (AnimatedButton(L.T("ReturnToEdit"))) ReturnToEdit();
    }

    private void DrawGlassViewToggles()
    {
        EditorControls.Toggle((L.IsChinese ? "方向键" : "Guide") + "###glass-directions", ref _directionGuide);
        ImGui.SameLine();
        EditorControls.Toggle((L.IsChinese ? "锁定轨道" : "Lock") + "###glass-lock-path", ref _pathLocked);
        ImGui.SameLine();
        EditorControls.Toggle(L.T("Angle") + "###glass-angle", ref _showArbitraryAngle);
    }

    private void DrawGlassViewOptions()
    {
        ImGui.Checkbox((L.IsChinese ? "方向键" : "Guide") + "###glass-directions", ref _directionGuide);
        ImGui.Checkbox((L.IsChinese ? "锁定轨道" : "Lock") + "###glass-lock-path", ref _pathLocked);
        ImGui.Checkbox(L.T("Angle") + "###glass-angle", ref _showArbitraryAngle);
    }

    private void DrawGlassZoomControl(float width)
    {
        bool ready = HasCurrentPlayback && _playback is not null;
        ImGui.BeginDisabled((byte)(ready ? 0 : 1));
        float zoom = (_playback?.Camera.Zoom ?? .85f) * 100;
        ImGui.SetNextItemWidth(width);
        if (ImGui.SliderFloat("##glass-zoom", ref zoom, 25, 200, "%.0f%%", 0) != 0 && ready)
        {
            _playback!.Camera.Zoom = zoom / 100;
            _playback.Camera.MarkDirty();
        }
        WidgetDraw.ItemTooltip(L.IsChinese ? "画布缩放" : "Canvas zoom");
        ImGui.EndDisabled();
    }

    private void DrawGlassAngleInput()
    {
        var b = GlassBounds;
        var origin = ImGui.GetMainViewport()->Pos;
        float height = Math.Max(b.HeaderHeight, ImGui.GetFrameHeight() + 2 * ImGui.GetStyle()->WindowPadding.y);
        BeginGlassCapsule("###glass-angle-input", WidgetDraw.V2(origin.x + b.Width * .5f - 110 * _uiScale,
            origin.y + b.ContentTop), WidgetDraw.V2(220 * _uiScale, height));
        ImGui.SetNextItemWidth(90 * _uiScale);
        bool submitted = DrawArbitraryAngleInput(out bool valid);
        ImGui.SameLine();
        bool selected = BranchEditTarget is null ? _hasFloorSelection : _branchHasFloorSelection;
        ImGui.BeginDisabled((byte)(valid && selected ? 0 : 1));
        if (ImGui.Button(L.T("AddTile"), default) != 0 || submitted && valid && selected)
            WithActiveTrack(InsertArbitraryAngle);
        ImGui.EndDisabled();
        ImGui.End();
    }

    private void DrawGlassAppearanceMenu()
    {
        if (ImGui.BeginMenu((L.IsChinese ? "外观" : "Glass") + "###glass-appearance") == 0) return;
        float opacity = _glassPreferences.Opacity * 100;
        float blur = _glassPreferences.Blur;
        bool dim = _glassPreferences.DimDuringPlayback;
        ImGui.SetNextItemWidth(200 * _uiScale);
        if (ImGui.SliderFloat(L.IsChinese ? "不透明度" : "Opacity", ref opacity, 20, 95, "%.0f%%", 0) != 0)
            _glassPreferences = _glassPreferences with { Opacity = opacity / 100 };
        ImGui.SetNextItemWidth(200 * _uiScale);
        if (ImGui.SliderFloat(L.IsChinese ? "背景模糊" : "Backdrop blur", ref blur, 0, 36, "%.0f px", 0) != 0)
            _glassPreferences = _glassPreferences with { Blur = blur };
        if (ImGui.Checkbox(L.IsChinese ? "播放时淡化面板" : "Dim panels during playback", ref dim) != 0)
            _glassPreferences = _glassPreferences with { DimDuringPlayback = dim };
        ImGui.EndMenu();
    }

    private void DrawGlassLayoutMenu()
    {
        if (ImGui.BeginMenu((L.IsChinese ? "布局" : "Layout") + "###glass-layout") == 0) return;
        if (ImGui.MenuItem(L.IsChinese ? "原型悬浮布局" : "Floating glass layout", null,
                (byte)(_glassPreferences.Docked ? 0 : 1)) != 0) ResetGlassLayout(docked: false);
        if (ImGui.MenuItem(L.IsChinese ? "停靠布局（默认）" : "Docked layout (default)", null,
                (byte)(_glassPreferences.Docked ? 1 : 0)) != 0) ResetGlassLayout(docked: true);
        bool locked = _glassPreferences.LockLayout;
        if (ImGui.Checkbox(L.IsChinese ? "锁定停靠布局" : "Lock docked layout", ref locked) != 0)
            _glassPreferences = _glassPreferences with { LockLayout = locked };
        ImGui.Separator();
        if (ImGui.MenuItem(L.T("ResetLayout")) != 0) ResetGlassLayout(_glassPreferences.Docked);
        ImGui.TextDisabled(L.IsChinese ? "拖动标题栏或标签：浮动、停靠、合并与拆分" : "Drag titles or tabs to float, dock, merge and split.");
        ImGui.TextDisabled(L.IsChinese ? "关闭的面板可从「视图」菜单重新打开" : "Reopen closed panels from the View menu.");
        ImGui.EndMenu();
    }

    private void ResetGlassLayout(bool docked)
    {
        _glassPreferences = _glassPreferences with { Docked = docked };
        _resetLayout = _showSettings = _showDecorations = _showInspector = _showPalette = _showTimeline = true;
        SaveGlassWorkspace();
    }

    private void DrawGlassZenExit()
    {
        var b = GlassBounds;
        var origin = ImGui.GetMainViewport()->Pos;
        string label = L.IsChinese ? "退出无UI模式 (Alt+H)" : "Exit No-UI Mode (Alt+H)";
        float height = Math.Max(b.HeaderHeight, ImGui.GetFrameHeight() + 2 * ImGui.GetStyle()->WindowPadding.y);
        float width = Math.Max(180 * _uiScale, ButtonWidth(label) + 2 * ImGui.GetStyle()->WindowPadding.x);
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_Alpha, ImGui.GetStyle()->Alpha * .1f);
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_Button, WidgetDraw.V4(15 / 255f, 21 / 255f, 34 / 255f, 1));
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_ButtonHovered, WidgetDraw.V4(32 / 255f, 56 / 255f, 89 / 255f, 1));
        ImGui.PushStyleColor((int)ImGuiCol.ImGuiCol_ButtonActive, WidgetDraw.V4(36 / 255f, 76 / 255f, 131 / 255f, 1));
        // A regular glass backdrop would stay opaque behind the faded button.
        BeginGlassCapsule("###glass-zen-exit", WidgetDraw.V2(origin.x + b.Width - b.Margin - width,
            origin.y + b.Margin), WidgetDraw.V2(width, height), ImGuiWindowFlags.ImGuiWindowFlags_NoBackground,
            drawBackdrop: false);
        if (ImGui.Button(label, WidgetDraw.V2(-1, 0)) != 0)
            _canvasOnlyToggleRequested = true;
        ImGui.End();
        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar();
    }
}
