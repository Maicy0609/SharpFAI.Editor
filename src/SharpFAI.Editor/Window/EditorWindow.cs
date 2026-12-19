using System.Diagnostics;
using ImGui4NET;
using SharpFAI.Player;
using SharpFAI.Editor.Canvas;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Diagnostics;
using SharpFAI.Editor.Inspector;
using SharpFAI.Editor.Presentation;
using SharpFAI.ModApi;
using ImGui4NET.Backend.OpenGL3;
using NativeFileDialog;
using Newtonsoft.Json.Linq;
using OpenTK.Mathematics;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Desktop;
using SharpFAI.Player.Engine;
using Thrust.Audio;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow : EditorPlatformHost
{
    private static string SettingsWindow => L.T("Settings") + "###settings";
    private static string DecorationsWindow => L.T("Decorations") + "###decorations";
    private static string CanvasWindow => L.T("Chart") + "###canvas";
    private string InspectorWindow => L.T(_inspectDecoration && _decoration?.Parent is not null
        ? "DecorationInspector" : "TileInspector") + "###inspector";
    private string PaletteWindow => L.T(_showTimeline ? _showPalette ? "TimelineAndEvents" : "Timeline" : "Palette") + "###palette";
    private static string ParticleWindow => L.T("ParticleEditor") + "###particle";
    private static string FreqTrackWindow =>
        (L.IsChinese ? "辅助铺设工具" : "Frequency Track") + "###freq-track";
    private static string BranchWindow => (L.IsChinese ? "分轨" : "Branches") + "###branches";
    private static string BranchCanvasWindow => (L.IsChinese ? "分轨画布" : "Branch canvas") + "###branch-canvas";
    private static uint EditorDockspaceId => GlassDockLayout.Id;

    private readonly EditorRuntimePerformance _runtimePerformance = new();
    private readonly EditorGpuTiming _gpuTiming = new();
    private readonly EditorCatalog _catalog;
    private EditorDocument _document;
    private ImGuiContext* _context;
    private WindowInputMethod? _inputMethod;
    private bool _backendInitialized;
    private bool _resetLayout = true;
    private bool _showSettings = true;
    private bool _showDecorations = true;
    private bool _showInspector = true;
    private bool _showPalette = true;
    private bool _showBranches;
    private bool _showBranchCanvas;
    private bool _showShortcuts;
    private bool _canvasOnly;
    private bool _canvasOnlyToggleRequested;
    private bool _showBrickNumbers = true;
    private bool _openFindFloor;
    private int _findFloor;
    private string? _findFloorDraft;
    private bool _allowClose;
    private bool _closeRequested;
    private bool _openConfirm;
    private Action? _pending;
    private string? _error;
    private bool _openError;
    private readonly MenuBarFrameRate _menuBarFrameRate = new();
    private int _floor;
    private int _category;
    private string? _eventType;
    private int _eventPage;
    private bool _inspectDecoration;
    private JObject? _decoration;
    private JObject? _particle;
    private bool _showParticle;
    private bool _focusDecorations;
    private bool _focusParticle;
    private static readonly Dictionary<string, List<string>> LevelFilter = new() { ["ADOFAI / ZIP"] = ["adofai", "zip"] };

    public EditorWindow(NativeWindowSettings settings, EditorCatalog catalog, EditorDocument document, string? commandLineLanguage)
        : base(settings)
    {
        _catalog = catalog;
        _document = document;
        _commandLineLanguage = commandLineLanguage;
    }

    protected override void OnLoad()
    {
        ImGuiIO* io;
#if !ANDROID
        base.OnLoad();
        _context = ImGui.CreateContext();
        ImGui.SetCurrentContext(_context);
#endif
        InitializeMods();
        io = ImGui.GetIO();
        io->IniFilename = null;
        io->LogFilename = null;
        io->ConfigFlags |= (int)ImGuiConfigFlags.ImGuiConfigFlags_DockingEnable;
#if !ANDROID
        _backendInitialized = ImGui_ImplOpenGL3.Init("#version 330") != 0;
        if (!_backendInitialized)
            throw new InvalidOperationException(L.T("ImGuiInitError"));
#endif

        ImGui.StyleColorsDark();
        ImGuiStyle* style = ImGui.GetStyle();
        style->WindowRounding = 6;
        style->ChildRounding = 6;
        style->PopupRounding = 6;
        style->FrameRounding = 5;
        style->TabRounding = 4;
        style->GrabRounding = 4;
        style->ScrollbarRounding = 6;
        style->WindowPadding = WidgetDraw.V2(12, 9);
        style->FramePadding = WidgetDraw.V2(8, 5);
        style->ItemSpacing = WidgetDraw.V2(8, 6);
        style->ItemInnerSpacing = WidgetDraw.V2(6, 5);
        style->CellPadding = WidgetDraw.V2(6, 4);
        style->WindowBorderSize = 0;
        style->ChildBorderSize = 1;
        style->FrameBorderSize = 1;
        style->TabBarBorderSize = 0;
        style->SeparatorSize = 1;
        style->ScrollbarSize = 12;
        style->GrabMinSize = 10;
        style->DisabledAlpha = 0.5f;
#if ANDROID
        ImGuiStyle.ScaleAllSizes(style, UiScale);
#endif
        ApplyTheme(style);
        ApplyGlassTheme(style);
        _uiTheme.CaptureDefaults();
        _settingsWindow.Theme = _uiTheme;
#if ANDROID
        ApplicationFont.LoadInterfaceFont(io, 13f * UiScale);
#else
        ApplicationFont.LoadInterfaceFont(io, 15f);
#endif
        LoadApplicationSettings();
        LoadEditorLayout();
        LoadGlassWorkspace();
        _lastChartPath = _recentChart.Read();
        RememberOpenedChart();
        InitializePlayback();
        OpenInitialBranch();
#if !ANDROID
        _inputMethod = WindowInputMethod.Create(WindowPtr);
        TextInput += e => ImGuiIO.AddInputCharacter(io, (uint)e.Unicode);
        MouseWheel += e =>
        {
            ReleaseRemoteInput();
            FeedEditorWheel(io, e.OffsetX, e.OffsetY,
                KeyboardState.IsKeyDown(Keys.LeftControl) || KeyboardState.IsKeyDown(Keys.RightControl),
                KeyboardState.IsKeyDown(Keys.LeftShift) || KeyboardState.IsKeyDown(Keys.RightShift),
                KeyboardState.IsKeyDown(Keys.LeftAlt) || KeyboardState.IsKeyDown(Keys.RightAlt));
        };
        MouseMove += _ => FeedMouse();
        MouseDown += e => { FeedMouse(); FeedPlaybackMouse(e.Button, true); };
        MouseUp += e => { FeedMouse(); FeedPlaybackMouse(e.Button, false); };
        KeyDown += e => { ReleaseRemoteInput(); FeedEditorKey(e, true); };
        KeyUp += e => { ReleaseRemoteInput(); FeedEditorKey(e, false); };
#endif
        UpdateTitle();
    }

    protected override void OnRenderFrame(FrameEventArgs args)
    {
#if !ANDROID
        base.OnRenderFrame(args);
#endif
        bool monitor = !_canvasOnly && _playbackPerformance.IsOpen && ClientSize.X > 0 && ClientSize.Y > 0;
        long cpuStart = monitor ? Stopwatch.GetTimestamp() : 0;
        if (!monitor)
        {
            _runtimePerformance.Suspend();
            _gpuTiming.Suspend();
        }
        TickMods();
        ApplyPendingApplicationSettings();
        _autoBackup.Update(_document, GetBranchDraft(_document));
        bool visible = ClientSize.X > 0 && ClientSize.Y > 0;
        bool samplePerformance = visible && _playback?.IsPlaying == true &&
            _videoExport?.Request is null && _modFrameJob is null;
        using var performance = _modPerformanceJob is { } profile
            ? profile.Metrics.BeginFrame(samplePerformance && profile.Sampling)
            : _playbackPerformance.BeginFrame(_document, samplePerformance);
        if (!visible)
        {
            AdvanceModPerformance();
            return;
        }
        UpdateVideoRender();
        UpdateModFrameCapture();
        if (monitor) _gpuTiming.BeginFrame();
        ImGuiIO* io = ImGui.GetIO();
        io->DisplaySize = WidgetDraw.V2(ClientSize.X, ClientSize.Y);
        io->DisplayFramebufferScale = WidgetDraw.V2(FramebufferSize.X / (float)ClientSize.X, FramebufferSize.Y / (float)ClientSize.Y);
        io->DeltaTime = Math.Clamp((float)args.Time, 0.0001f, 0.1f);
#if !ANDROID
        ImGui_ImplOpenGL3.NewFrame();
#endif
        FeedRemoteInput(io);
        _settingsWindow.BeginFrame(io);
        _uiTheme.Apply(_settingsWindow.PreviewTheme ?? _applicationSettings.Theme, UiScale * _uiScale);
        if (!_uiTheme.Settings.Metrics.ContainsKey("ScrollbarSize")) ImGui.GetStyle()->ScrollbarSize = Math.Max(18f * UiScale * _uiScale, 18f);
        if (!_uiTheme.Settings.Metrics.ContainsKey("GrabMinSize")) ImGui.GetStyle()->GrabMinSize = Math.Max(10f * UiScale * _uiScale, 10f);
        ImGui.NewFrame();
        using var windowThemes = _windowThemes.BeginFrame(_settingsWindow.PreviewWindowThemes ?? _applicationSettings.WindowThemes,
            UiScale * _uiScale);
        BeginGlassFrame();
        ProcessExternalOpenRequests();
        if (_closeRequested)
        {
            _closeRequested = false;
            SetCanvasOnly(false);
            RequestClose();
        }
        ApplyViewShortcuts();
        UpdateCanvasEditTargetFromFocus();
        if (_canvasOnly || !_showTimeline) EndTimelineRangePreview();
        if (_canvasOnly)
            ImGui.DockSpaceOverViewport(EditorDockspaceId, ImGui.GetMainViewport(),
                (int)ImGuiDockNodeFlags.ImGuiDockNodeFlags_KeepAliveOnly);
        else
        {
            _menuBarFrameRate.Sample(args.Time);
        }
        KeyModifiers? spaceModifiers = _spacePressModifiers;
        _spacePressModifiers = null;
#if ANDROID
        if (spaceModifiers is null && Pressed(ImGuiKey.ImGuiKey_Space))
            spaceModifiers = (io->KeyCtrl != 0 ? KeyModifiers.Control : 0) | (io->KeyShift != 0 ? KeyModifiers.Shift : 0) |
                (io->KeyAlt != 0 ? KeyModifiers.Alt : 0) | (io->KeySuper != 0 ? KeyModifiers.Super : 0);
#endif
        bool editorHandlesShortcuts = _modUi?.HandleShortcuts(ShortcutContextBlocked || _canvasOnly) != true && _modUi?.HasFocus != true;
        if (editorHandlesShortcuts && spaceModifiers is null)
            HandleShortcuts();
        _multiTrackWindowFocused = _multiTrackCanToggle = false;
        _numericDrawn = false;
        UpdatePlayback();
        UpdateBranchPlayback();
        BeginModPerformanceSample();
        if (_canvasOnly)
            DrawCanvasOnly();
        else
        {
            if (_glassPreferences.WindowedCanvas)
            {
                // Submit the dock host first so the main view can use its central node.
                DrawDockspace();
                DrawCanvas();
            }
            else
            {
                DrawCanvas();
                UpdateGlassBackdrop();
                DrawDockspace();
            }
            DrawMenu();
            DrawSettings();
            DrawDecorations();
            // Keep Tab available for branch-editing shortcuts.
            ImGui.PushItemFlag((int)ImGuiItemFlags.ImGuiItemFlags_NoTabStop, 1);
            DrawBranchCanvasWindow();
            DrawBranches();
            ImGui.PopItemFlag();
        }
        _speedWheels.Clear();
        if (!_canvasOnly)
        {
            DrawInspectorInActiveCanvas();
            DrawPalette();
            DrawParticleEditor();
            DrawShortcuts();
            DrawFindComment();
            DrawVideoRender();
            if (_playbackPerformance.IsOpen)
                _playbackPerformance.Draw(SeekPerformanceSample, _runtimePerformance.Sample(L.IsChinese,
                    _gpuTiming.Milliseconds, _gpuTiming.RendererName, _gpuTiming.IsSupported != false));
            DrawAudioMonitor();
            DrawFreqTrack();
            DrawSpeedEnvelope();
            DrawMultiTrackWindow();
            DrawApplicationUpdate();
            DrawAbout();
            DrawDialogs();
            DrawCompatibleExport();
            _settingsWindow.Draw(L.IsChinese, editor: true, SharpFAI.Player.ApplicationSettings.EditorDefaults,
                TryApplyApplicationSettings, DrawModSettings, DrawGlassSettingsBackdrop);
            if (_playback is { } renderer)
                _audioCalibration.Draw(renderer, L.IsChinese);
            DrawSaveNotice();
        }
        else
        {
            DrawGlassZenExit();
            _audioMonitor.ClearSource();
            if (_multiTrackPreview?.IsPlaying == true)
                _multiTrackPreview.Pause();
        }
        _modUi?.DrawWindows(_settingsWindow.IsOpen);
        if (!_numericDrawn)
            FinishNumericEdit();
        // The focused window and active widget are known after all editor windows have been drawn.
        if (editorHandlesShortcuts)
            ApplyPlaybackShortcuts(spaceModifiers);
        // Ctrl+Space must reach the chart even when there is no selected tile. Text fields still own the IME.
        _inputMethod?.Update(IsFocused, !ShortcutOverlayOpen);
        UpdateTitle();
        _glassPlacePanels = false;
        _glassFitPanels = false;

#if !ANDROID
        GL.Viewport(0, 0, FramebufferSize.X, FramebufferSize.Y);
        ImVec4 background = *ImGui.GetStyleColorVec4((int)ImGuiCol.ImGuiCol_DockingEmptyBg);
        GL.ClearColor(background.x, background.y, background.z, background.w);
        GL.Clear(ClearBufferMask.ColorBufferBit);
        ImGui.Render();
        _uiShaderRenderer.Render(ImGui.GetDrawData(), _modUi?.Host.Entries<EditorUiShader>(UiHost.Editor));
        if (monitor) _gpuTiming.EndFrame();
        _windowStream.Current?.Capture(FramebufferSize.X, FramebufferSize.Y);
        if (monitor) _runtimePerformance.CpuFrameMilliseconds = Stopwatch.GetElapsedTime(cpuStart).TotalMilliseconds;
        SwapBuffers();
#endif
        performance.Present();
        AdvanceModPerformance();
    }

    private static void DrawWindowBorder()
    {
        const float thickness = 2f;
        ImGuiViewport* viewport = ImGui.GetMainViewport();
        ImVec2 min = WidgetDraw.V2(viewport->Pos.x + thickness * .5f, viewport->Pos.y + thickness * .5f);
        ImVec2 max = WidgetDraw.V2(viewport->Pos.x + viewport->Size.x - thickness * .5f,
            viewport->Pos.y + viewport->Size.y - thickness * .5f);
        WidgetDraw.Outline(ImGui.GetForegroundDrawList(viewport), min, max,
            WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_CheckMark, .85f), rounding: 0, thickness: thickness);
    }

    private static void ApplyTheme(ImGuiStyle* style)
    {
        ImVec4* colors = (ImVec4*)&style->Colors;
        const uint accent = 0x82BAFF, accentBright = 0xACD5FF;
        const uint selected = 0x244C83, hovered = 0x2C5C9D, active = 0x306AB6;
        const uint background = 0x0A1221, panel = 0x111D32, inset = 0x0E182A, border = 0x45638E;

        void Set(ImGuiCol index, uint rgb, float alpha = 1f)
        {
            colors[(int)index] = WidgetDraw.V4(((rgb >> 16) & 255) / 255f,
                ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha);
        }

        Set(ImGuiCol.ImGuiCol_WindowBg, panel);
        Set(ImGuiCol.ImGuiCol_ChildBg, inset);
        Set(ImGuiCol.ImGuiCol_PopupBg, 0x172740);
        Set(ImGuiCol.ImGuiCol_MenuBarBg, background);
        Set(ImGuiCol.ImGuiCol_TitleBg, inset);
        Set(ImGuiCol.ImGuiCol_TitleBgActive, 0x1B3151);
        Set(ImGuiCol.ImGuiCol_TitleBgCollapsed, background);
        Set(ImGuiCol.ImGuiCol_DockingEmptyBg, background);
        Set(ImGuiCol.ImGuiCol_ModalWindowDimBg, 0x060B16, .62f);

        Set(ImGuiCol.ImGuiCol_Text, 0xEBF2FF);
        Set(ImGuiCol.ImGuiCol_TextDisabled, 0xA0B3D0);
        Set(ImGuiCol.ImGuiCol_TextSelectedBg, active, .85f);
        Set(ImGuiCol.ImGuiCol_InputTextCursor, accent);

        Set(ImGuiCol.ImGuiCol_Border, border, .60f);
        Set(ImGuiCol.ImGuiCol_BorderShadow, 0x000000, 0f);
        Set(ImGuiCol.ImGuiCol_Separator, 0x324969);
        Set(ImGuiCol.ImGuiCol_SeparatorHovered, accent, .65f);
        Set(ImGuiCol.ImGuiCol_SeparatorActive, accent);

        Set(ImGuiCol.ImGuiCol_FrameBg, 0x182945);
        Set(ImGuiCol.ImGuiCol_FrameBgHovered, 0x203859);
        Set(ImGuiCol.ImGuiCol_FrameBgActive, selected);
        Set(ImGuiCol.ImGuiCol_Button, 0x1C3151);
        Set(ImGuiCol.ImGuiCol_ButtonHovered, hovered);
        Set(ImGuiCol.ImGuiCol_ButtonActive, active);
        Set(ImGuiCol.ImGuiCol_Header, selected);
        Set(ImGuiCol.ImGuiCol_HeaderHovered, hovered);
        Set(ImGuiCol.ImGuiCol_HeaderActive, active);
        Set(ImGuiCol.ImGuiCol_CheckMark, accent);
        Set(ImGuiCol.ImGuiCol_CheckboxSelectedBg, selected);
        Set(ImGuiCol.ImGuiCol_SliderGrab, 0x619BE9);
        Set(ImGuiCol.ImGuiCol_SliderGrabActive, accentBright);

        Set(ImGuiCol.ImGuiCol_Tab, inset);
        Set(ImGuiCol.ImGuiCol_TabHovered, hovered);
        Set(ImGuiCol.ImGuiCol_TabSelected, selected);
        Set(ImGuiCol.ImGuiCol_TabSelectedOverline, accent);
        Set(ImGuiCol.ImGuiCol_TabDimmed, inset);
        Set(ImGuiCol.ImGuiCol_TabDimmedSelected, 0x1C3456);
        Set(ImGuiCol.ImGuiCol_TabDimmedSelectedOverline, accent, .55f);

        Set(ImGuiCol.ImGuiCol_ScrollbarBg, background);
        Set(ImGuiCol.ImGuiCol_ScrollbarGrab, 0x385477);
        Set(ImGuiCol.ImGuiCol_ScrollbarGrabHovered, 0x4C72A0);
        Set(ImGuiCol.ImGuiCol_ScrollbarGrabActive, 0x5F91D0);
        Set(ImGuiCol.ImGuiCol_ResizeGrip, accent, .14f);
        Set(ImGuiCol.ImGuiCol_ResizeGripHovered, accent, .40f);
        Set(ImGuiCol.ImGuiCol_ResizeGripActive, accent, .70f);

        Set(ImGuiCol.ImGuiCol_PlotLines, accent);
        Set(ImGuiCol.ImGuiCol_PlotLinesHovered, accentBright);
        Set(ImGuiCol.ImGuiCol_PlotHistogram, 0x619BE9);
        Set(ImGuiCol.ImGuiCol_PlotHistogramHovered, accent);

        Set(ImGuiCol.ImGuiCol_TableHeaderBg, 0x182842);
        Set(ImGuiCol.ImGuiCol_TableBorderStrong, border, .65f);
        Set(ImGuiCol.ImGuiCol_TableBorderLight, border, .36f);
        Set(ImGuiCol.ImGuiCol_TableRowBg, 0x000000, 0f);
        Set(ImGuiCol.ImGuiCol_TableRowBgAlt, accent, .04f);

        Set(ImGuiCol.ImGuiCol_NavCursor, accent);
        Set(ImGuiCol.ImGuiCol_NavHighlight, accent, .35f);
        Set(ImGuiCol.ImGuiCol_DockingPreview, accent, .35f);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
#if !ANDROID
        base.OnClosing(e);
#endif
        if (!_allowClose && HasUnsavedChartChanges)
        {
            e.Cancel = true;
            _closeRequested = true;
        }
    }

    protected override void OnFocusedChanged(FocusedChangedEventArgs e)
    {
#if !ANDROID
        base.OnFocusedChanged(e);
#endif
        if (_context != null)
            ImGuiIO.AddFocusEvent(ImGui.GetIO(), (byte)(e.IsFocused ? 1 : 0));
        if (!e.IsFocused)
        {
            _spacePressModifiers = null;
            _inputMethod?.Restore();
            ResetCanvasGesture();
            _dragDecoration = null;
            ReleasePlaybackInput();
        }
    }

    protected override void OnUnload()
    {
        SaveGlassWorkspace();
        EndModPerformance();
#if ANDROID
        SaveEditorLayout();
#else
        if (_context != null)
            SaveEditorLayout();
#endif
        _applicationUpdate?.Dispose();
        CancelMissingMusicSearch();
        CancelCompatibleExport();
        _autoBackup.CompleteWrite(wait: true);
        _displayFrameLimit.Dispose();
        _inputMethod?.Dispose();
        _audioCalibration.Dispose();
        DisposeVideoRender();
        DisposeModFrameCapture();
        DisposeMultiTrackPreview();
        DisposePlayback();
        // The main track, branches, and output preview share the same OpenAL device.
        AudioEngine.Shutdown();
        _modUi?.Shutdown();
        _windowStream.Dispose();
        DisposeRichLevelTextPreviews();
        _eventPaletteIcons.Dispose();
        _gpuTiming.Dispose();
        _runtimePerformance.Dispose();
        _uiShaderRenderer.Dispose();
        _glassBackdrop.Dispose();
        _windowThemes.Dispose();
        #if !ANDROID
        if (_backendInitialized)
            ImGui_ImplOpenGL3.Shutdown();
        if (_context != null)
            ImGui.DestroyContext(_context);
#endif
#if !ANDROID
        base.OnUnload();
#endif
    }

    private void DrawDockspace()
    {
        DrawGlassDockspace();
    }

    private void ResetDockspace(uint dock, ImGuiViewport* viewport)
    {
        _resetLayout = false;
        _restoreLayoutDocks = _preserveRestoredFooterSize = false;
        _glassPlacePanels = true;
        var slots = GlassDockLayout.Build(GlassBounds, viewport->Pos, _glassPreferences.Docked,
            SettingsWindow, DecorationsWindow, InspectorWindow, PaletteWindow);
        if (_glassPreferences.WindowedCanvas)
        {
            ImGui.DockBuilderDockWindow(WindowedCanvasWindow, slots.Center);
            ImGui.DockBuilderFinish(dock);
        }
        _footerDock = slots.Footer;
        _footerContentHeight = _appliedFooterContentHeight = null;
        _modUi?.SetDocks(slots.Left, slots.Right == 0 ? slots.Center : slots.Right,
            slots.Footer == 0 ? slots.Center : slots.Footer, slots.Center);
    }

    private void ResizeFooterDock()
    {
        // Only resize when measured content changes, so the user can still move the splitter.
        if (!(_showPalette || _showTimeline) || _footerContentHeight is not float desired ||
            _appliedFooterContentHeight == desired || _resetLayout || _footerDock == 0) return;
        var footer = ImGui.DockBuilderGetNode(_footerDock);
        if (footer == null || footer->ParentNode == null || footer->ParentNode->SplitAxis != ImGuiAxis.ImGuiAxis_Y)
            return;
        var children = footer->ParentNode->ChildNodes;
        var sibling = children.e0 == footer ? children.e1 : children.e0;
        if (sibling == null) return;
        float total = sibling->Size.y + footer->Size.y;
        if (total <= 0) return;

        _appliedFooterContentHeight = desired;
        float maximum = total * .65f;
        footer->SizeRef.y = Math.Clamp(desired, Math.Min(ImGui.GetFrameHeightWithSpacing() * 2, maximum), maximum);
        sibling->SizeRef.y = total - footer->SizeRef.y;
    }

    private void DrawMenu()
    {
        if (!BeginGlassMenu())
            return;
        if (!_glassCompactMenu || ImGui.BeginMenu((L.IsChinese ? "菜单" : "Menu") + "###glass-main-menu") != 0)
        {
            DrawMenuItems();
            if (_glassCompactMenu) ImGui.EndMenu();
        }
        DrawGlassHeaderDetails();
        DrawGlassControls();
        EndGlassMenu();
        if (_showArbitraryAngle) DrawGlassAngleInput();
    }

    private void DrawMenuItems()
    {
        if (ImGui.BeginMenu(L.T("MenuFile")) != 0)
        {
            if (ImGui.MenuItem(L.T("New"), "Ctrl+N") != 0) NewLevel();
            if (ImGui.MenuItem(L.T("Open"), "Ctrl+O") != 0) Confirm(Open);
            DrawOpenLastChartMenuItem();
            if (ImGui.MenuItem(L.T("Save"), "Ctrl+S") != 0) Save();
            if (ImGui.MenuItem(L.T("SaveAs"), "Ctrl+Shift+S") != 0) Save(true);
            if (ImGui.MenuItem(L.IsChinese ? "导出原版兼容副本…" : "Export vanilla-compatible copy…") != 0)
                PrepareCompatibleExport();
            _modUi?.DrawItems(MenuSlot.File);
            ImGui.Separator();
            if (ImGui.MenuItem(L.T("Exit")) != 0) RequestClose();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(L.T("MenuEdit")) != 0)
        {
            EditorDocument editTarget = BranchEditTarget ?? _document;
            EditItem("Undo", "Ctrl+Z", TrackEditCommand.Undo, editTarget.CanUndo);
            EditItem("Redo", "Ctrl+Y", TrackEditCommand.Redo, editTarget.CanRedo);
            EditItem("Copy", "Ctrl+C", TrackEditCommand.Copy);
            EditItem("Cut", "Ctrl+X", TrackEditCommand.Cut);
            EditItem("Paste", "Ctrl+V", TrackEditCommand.Paste);
            EditItem("DeleteSelection", "Delete", TrackEditCommand.Delete);
            _modUi?.DrawItems(MenuSlot.Edit);
            ImGui.EndMenu();

            void EditItem(string label, string shortcut, TrackEditCommand command, bool enabled = true)
            {
                if (ImGui.MenuItem(L.T(label), shortcut, 0, (byte)(enabled ? 1 : 0)) != 0)
                    ExecuteTrackEdit(command);
            }
        }
        if (ImGui.BeginMenu(L.T("MenuView")) != 0)
        {
            if (ImGui.MenuItem(L.T("Fullscreen"), "Alt+Enter", (byte)(_windowMode.IsFullscreen ? 1 : 0)) != 0)
                _windowMode.RequestToggle();
            if (ImGui.MenuItem(L.T("CanvasOnly"), "Alt+H") != 0)
                _canvasOnlyToggleRequested = true;
            DrawMainCanvasMenu();
            if (SceneViewAvailable && ImGui.MenuItem(L.T("SceneView3D"), null, (byte)(_showSceneView ? 1 : 0)) != 0)
                SetSceneView(!_showSceneView);
            if (ImGui.MenuItem(L.T("AudioCalibration"), null, 0, (byte)(_videoExport?.Request is null ? 1 : 0)) != 0)
                OpenAudioCalibration();
            ImGui.Separator();
            ToggleMenu(L.T("Settings"), ref _showSettings);
            ToggleMenu(L.T("Decorations"), ref _showDecorations);
            ToggleMenu(L.T("Inspector"), ref _showInspector);
            ToggleMenu(L.T("Palette"), ref _showPalette);
            ToggleMenu(L.T("Timeline"), ref _showTimeline);
            ToggleMenu(L.IsChinese ? "分轨" : "Branches", ref _showBranches);
            ToggleMenu(L.IsChinese ? "分轨画布" : "Branch canvas", ref _showBranchCanvas);
            ToggleMenu(L.T("FloorNumbers"), ref _showBrickNumbers, "Ctrl+F");
            _modUi?.DrawItems(MenuSlot.View);
            _modUi?.DrawWindowMenu();
            ImGui.Separator();
            if (ImGui.MenuItem(L.T("ResetLayout")) != 0)
            {
                _showSettings = _showDecorations = _showInspector = _showPalette = _showTimeline = _resetLayout = true;
                _showParticle = false;
                _showFreqTrack = false;
                _showMultiTrackWindow = false;
            }
            ImGui.Separator();
            DrawGlassAppearanceMenu();
            DrawGlassLayoutMenu();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(L.T("Chart")) != 0)
        {
            if (ImGui.BeginMenu(L.IsChinese ? "分轨" : "Branches") != 0)
            {
                if (ImGui.MenuItem(L.IsChinese ? "创建分轨" : "Create branch", "Ctrl+Shift+B", 0,
                        (byte)(BranchEditTarget is null && CanCreateBranch() ? 1 : 0)) != 0)
                    CreateBranchFromSelection();
                if (ImGui.MenuItem(L.IsChinese ? "导入谱面为分轨…" : "Import chart as branch…", null, 0,
                        (byte)(CanCreateBranch() ? 1 : 0)) != 0)
                    ImportBranchChart();
                if (ImGui.MenuItem(L.IsChinese ? "导出当前分轨谱面…" : "Export current branch chart…", null, 0,
                        (byte)(ActiveBranch is not null ? 1 : 0)) != 0)
                    ExportBranchChart();
                if (ImGui.MenuItem(L.IsChinese ? "显示分轨窗口" : "Show branch window", "Ctrl+Shift+M") != 0)
                    _showBranches = true;
                if (ImGui.MenuItem(L.IsChinese ? "显示分轨画布" : "Show branch canvas") != 0)
                    _focusBranchCanvas = _showBranchCanvas = _branchEditor is not null;
                if (ImGui.MenuItem(L.IsChinese ? "多轨成品预览与导出…" : "Preview and export multi-track…", null, 0,
                        (byte)((_branchMain ?? _document).Branches.Count > 0 ? 1 : 0)) != 0)
                {
                    _showMultiTrackWindow = true;
                    _focusMultiTrackWindow = true;
                }
                if (ImGui.MenuItem(L.IsChinese ? "返回主轨" : "Return to main track", null, 0,
                        (byte)(_branchMain is null ? 0 : 1)) != 0)
                    ReturnToMainTrack();
                ImGui.EndMenu();
            }
            ImGui.Separator();
            if (ImGui.MenuItem(L.T("FindFloorCommand"), "Alt+;") != 0) OpenFindFloor();
            if (ImGui.MenuItem(L.T("GoToStart"), "Home") != 0) WithActiveTrack(() => SelectFloor(0, true));
            if (ImGui.MenuItem(L.T("GoToEnd"), "End") != 0) WithActiveTrack(() => SelectFloor(_document.LastFloor, true));
            ImGui.Separator();
            if (ImGui.MenuItem(L.T("ChartPreview"), null, (byte)(_playbackView == PlaybackView.Preview ? 1 : 0)) != 0)
                SwitchPlaybackView(PlaybackView.Preview);
            if (ImGui.MenuItem(L.T("PlayFromTile"), "Space / P") != 0) StartFromShortcut();
            if (ImGui.MenuItem(L.T("ConfiguredSpeed"), "Ctrl+Space") != 0) StartFromShortcut(PlaybackRate.Configured);
            if (ImGui.MenuItem(L.T("HalfSpeed"), "Ctrl+P") != 0) StartFromShortcut(PlaybackRate.Half);
            if (ImGui.MenuItem(L.T("Manual"), "Alt+A", (byte)(_manualPlay ? 1 : 0)) != 0) SetManualPlayMode(!_manualPlay);
            if (ImGui.MenuItem(L.T("NoFail"), "Alt+N", (byte)(_noFail ? 1 : 0)) != 0) SetNoFail(!_noFail);
            if (ImGui.MenuItem(L.T("FindCommentCommand"), "Alt+F") != 0) _openFindComment = true;
            if (ImGui.MenuItem(L.T("ReturnToEdit"), "Esc") != 0) ReturnToEdit();
            _modUi?.DrawItems(MenuSlot.Chart);
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(L.T("MenuRender")) != 0)
        {
            if (ImGui.MenuItem(L.T("VideoRenderTitle") + "…") != 0) OpenVideoRender();
            if (_timelineDocument == _document && _chartTimeline.PlaybackRange is { IsValid: true } range &&
                ImGui.MenuItem(L.T("TimelineExportRange") + "…") != 0)
                OpenVideoRender(range);
            _modUi?.DrawItems(MenuSlot.Render);
            _modUi?.DrawExportItems();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(L.T("MenuTools")) != 0)
        {
            if (ImGui.MenuItem(L.T("Decorations")) != 0) _showDecorations = _focusDecorations = true;
            if (ImGui.MenuItem(L.T("ParticleEditor"), null, 0, (byte)(IsSelectedParticle ? 1 : 0)) != 0) OpenParticle();
            ImGui.Separator();
            if (ImGui.MenuItem(L.T("PlaybackPerformance"), null, (byte)(_playbackPerformance.IsOpen ? 1 : 0)) != 0)
                _playbackPerformance.IsOpen = !_playbackPerformance.IsOpen;
            ToggleMenu(L.T("AudioMonitor"), ref _audioMonitor.IsOpen);
            ToggleMenu(L.IsChinese ? "辅助铺设工具" : "Frequency Track", ref _showFreqTrack);
            _modUi?.DrawItems(MenuSlot.Tools);
            ImGui.EndMenu();
        }
        _modUi?.DrawMenuBar();
        if (ImGui.BeginMenu(L.T("MenuHelp")) != 0)
        {
            ToggleMenu(L.T("Shortcuts"), ref _showShortcuts, "Alt+Shift+H");
            ImGui.Separator();
            if (ImGui.MenuItem(L.T("About")) != 0)
                _openAbout = true;
            if (_applicationUpdate is { } updater && ImGui.MenuItem(L.T("CheckForUpdates")) != 0)
                updater.CheckNow();
            _modUi?.DrawItems(MenuSlot.Help);
            ImGui.EndMenu();
        }
        DrawApplicationSettingsMenuItem();
    }

    private static void ToggleMenu(string label, ref bool shown, string? shortcut = null)
    {
        if (ImGui.MenuItem(label, shortcut, (byte)(shown ? 1 : 0)) != 0)
            shown = !shown;
    }

    private static bool Pressed(ImGuiKey key) => ImGui.IsKeyPressed(key, 0) != 0;

    private void Undo() { _pendingTiles.Clear(); _document.Undo(); ClampSelection(); }
    private void Redo() { _pendingTiles.Clear(); _document.Redo(); ClampSelection(); }

    private void ClampSelection()
    {
        _floor = Math.Clamp(_floor, 0, _document.LastFloor);
        if (_rangeAnchor is int anchor)
        {
            anchor = Math.Clamp(anchor, 0, _document.LastFloor);
            _rangeAnchor = anchor == _floor ? null : anchor;
        }
        _selectedDecorations.RemoveWhere(item => item.Parent is null);
        if (_decoration?.Parent is null)
        {
            _decoration = _selectedDecorations.LastOrDefault();
            _inspectDecoration = _decoration is not null;
        }
        if (_particle?.Parent is null)
            _showParticle = false;
        if (_dragDecoration?.Parent is null)
            _dragDecoration = null;
    }

    private void DeleteSelection(bool backwards = true)
    {
        if (_document.IsBranchDocument)
        {
            if (_hasFloorSelection)
            {
                var (first, last) = FloorRange;
                DeleteFloorRange(first, last, first - 1);
            }
            return;
        }
        _pendingTiles.Clear();
        if (_inspectDecoration && _decoration is not null)
        {
            DeleteDecorations(_selectedDecorations);
            return;
        }
        if (_hasFloorSelection)
        {
            var (first, last) = FloorRange;
            if (first == last && !backwards)
                DeleteFloorRange(first + 1, first + 1, first);
            else
                DeleteFloorRange(first, last, backwards ? first - 1 : first);
        }
        ClampSelection();
    }

    private void DeleteDecorations(IEnumerable<JObject> decorations)
    {
        _document.RemoveDecorations(decorations.Where(item => !DecorationLocked(item)));
        ClampSelection();
    }

    private void SetDocument(EditorDocument document, long? loadStarted = null)
    {
        if (_branchMain is not null && !ReferenceEquals(document, _branchMain) &&
            !ReferenceEquals(document, _branchEditor))
            ClearBranchSession();
        float uiScale = _uiScale;
        bool showSettings = _showSettings;
        bool showDecorations = _showDecorations;
        bool showInspector = _showInspector;
        bool showPalette = _showPalette;
        bool showTimeline = _showTimeline;
        bool showShortcuts = _showShortcuts;
        bool showSpectrum = _audioMonitor.IsOpen;
        bool showPerformance = _playbackPerformance.IsOpen;
        bool tilesOnly = _tilesOnly;
        _documentLoadStarted = loadStarted ?? System.Diagnostics.Stopwatch.GetTimestamp();
        _documentLoadSeconds = 0;
        SwitchPlaybackView(PlaybackView.Edit);
        // Present the last complete frame until the new document produces its first one.
        _document = document;
        if (document.HasBranchAuthoring || _branchMain?.HasBranchAuthoring == true)
            _showBranches = true;
        RefreshSetSpeedSyncDocument();
        _metronomeClockVersion = -1;
        _beatClock = null;
        _sceneFocus = _showSceneView;
        _sceneShapes.Clear();
        RememberOpenedChart();
        _decorationRowsKey = null;
        _decorationMarkersVersion = -1;
        _pendingCameraFocusVersion = -1;
        _decoration = _particle = null;
        _showParticle = _inspectDecoration = false;
        _selectedDecorations.Clear();
        _hideAllDecorations = _lockAllDecorations = false;
        _dragDecoration = null;
        _pendingTiles.Clear();
        _floorHitCycle.Reset();
        _savedEditCamera = null;
        _centerEditDecoration = null;
        SelectFloor(0, true);
        _showSettings = showSettings;
        _showDecorations = showDecorations;
        _showInspector = showInspector;
        _showPalette = showPalette;
        _showTimeline = showTimeline;
        _showShortcuts = showShortcuts;
        _audioMonitor.IsOpen = showSpectrum;
        _playbackPerformance.IsOpen = showPerformance;
        _tilesOnly = tilesOnly;
        ApplyUiScale(uiScale);
        // Keep the live dock tree when replacing a document. Reloading its INI
        // during a menu frame detaches panels before they are drawn as tabs.
        OpenInitialBranch();
    }

    private void OpenInitialBranch()
    {
        if (_branchEditor is not null)
            return;
        BranchTrack? branch = _document.Branches.FirstOrDefault(item => item.AnchorValid);
        if (branch is not null)
            OpenBranch(branch.Id);
    }

    private void NewLevel()
    {
        (Vector2 Position, float Zoom)? view = _playback is { } renderer
            ? (renderer.Camera.Position, renderer.Camera.Zoom)
            : null;
        float uiScale = _uiScale;
        Confirm(() =>
        {
            SetDocument(new());
            if (view is { } camera)
                _savedEditCamera = camera;
            ApplyUiScale(uiScale);
        });
    }

    private bool HasUnsavedChartChanges =>
        _document.Modified || _branchMain?.Modified == true || _branchEditor?.Modified == true;

    private void Confirm(Action next)
    {
        // A confirmation that is waiting for a save path still owns its continuation.
        if (_pending is not null) return;
        if (HasUnsavedChartChanges)
        {
            _pending = next;
            _openConfirm = true;
        }
        else
            next();
    }

    private void RequestClose()
    {
#if ANDROID
        if (_androidClose is { } close) CloseAndroidAfterConfirmation(close);
#else
        Confirm(() => { _allowClose = true; Close(); });
#endif
    }

    private void Open()
    {
#if ANDROID
        if (_androidOpenDialog?.Invoke(null, OpenLevelPath) != true)
            ShowError(new InvalidOperationException("Android file dialog is unavailable."));
        return;
#else
        try
        {
            string[]? paths = NativeFileDialog.NativeFileDialog.GetFileDialog()?.OpenFile(L.T("OpenLevel"),
                Path.GetDirectoryName(_document.Path) ?? "", new OpenFileFilter { Filter = LevelFilter });
            if (paths is { Length: > 0 })
                OpenLevelPath(paths[0]);
        }
        catch (Exception error) { ShowError(error); }
#endif
    }

    private void Save(bool saveAs = false, Action<bool>? completed = null)
    {
#if ANDROID
        if (!saveAs && _document.Path is { } current)
            SaveChosenPath(current, _document, completed);
        else
            SaveWithPathPicker(_androidSaveDialog, completed);
#else
        EditorDocument document = _document;
        string? file = document.Path;
        try
        {
            if (saveAs || file is null)
                file = NativeFileDialog.NativeFileDialog.GetFileDialog()?.SaveFile(L.T("SaveLevel"),
                    Path.GetDirectoryName(file) ?? "", Path.GetFileName(file) ?? "level.adofai",
                    new SaveFileFilter { Filter = new() { ["ADOFAI"] = "adofai" } });
        }
        catch (Exception error)
        {
            ShowError(error);
            file = null;
        }
        SaveChosenPath(file, document, completed);
#endif
    }

    private void SaveWithPathPicker(Func<string?, Action<string?>, bool, bool>? pickPath, Action<bool>? completed)
    {
        EditorDocument document = _document;
        try
        {
            if (pickPath?.Invoke(Path.GetFileName(document.Path) ?? "level.adofai",
                    path => SaveChosenPath(path, document, completed), true) == true)
                return;
        }
        catch (Exception error) { ShowError(error); }
        completed?.Invoke(false);
    }

    private void SaveChosenPath(string? path, EditorDocument document, Action<bool>? completed)
    {
        bool saved = false;
        if (!string.IsNullOrWhiteSpace(path) && _document == document)
        {
            try
            {
                if (!Path.HasExtension(path)) path += ".adofai";
                SaveToPath(path);
                saved = true;
            }
            catch (Exception error) { ShowError(error); }
        }
        completed?.Invoke(saved);
    }

    private void SaveToPath(string path, bool overwrite = true)
    {
        FinishNumericEdit();
        if (!CommitActiveBranch())
            throw new InvalidOperationException(L.IsChinese ? "无法保存当前分轨：主轨已不包含该分轨。"
                : "The current branch is no longer part of the main chart.");
        string? previous = _document.Path;
        _document.Save(path, overwrite);
        _savedAt = Stopwatch.GetTimestamp();
        if (previous != _document.Path) RememberOpenedChart();
    }

    private void ShowError(Exception error) { _error = error.Message; _openError = true; }

    private void OpenFindFloor()
    {
        _findFloor = BranchEditTarget is null ? _floor : _branchFloor;
        _findFloorDraft = null;
        _openFindFloor = true;
    }

    private void DrawDialogs()
    {
        DrawArchivePicker();
        DrawMissingMusicPrompt();
        if (_openFindFloor)
        {
            ImGui.OpenPopup(L.T("FindFloor"));
            ImGui.SetNextWindowFocus();
            _openFindFloor = false;
        }
        using (WindowThemeRuntime.Push(L.T("FindFloor"), "find-floor"))
        if (ImGui.BeginPopupModal(L.T("FindFloor")) != 0)
        {
            WindowThemeRuntime.DrawBackground();
            bool valid = DrawIntegerExpression(L.T("FloorNumber"), ref _findFloor, ref _findFloorDraft, 10, out bool submitted);
            ImGui.BeginDisabled((byte)(valid ? 0 : 1));
            bool locate = ImGui.Button(L.T("Locate"), default) != 0;
            ImGui.EndDisabled();
            if (valid && (locate || submitted))
            {
                WithActiveTrack(() => SelectFloor(_findFloor, true));
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button(L.T("Cancel"), default) != 0 || Pressed(ImGuiKey.ImGuiKey_Escape))
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
        if (_openConfirm)
        {
            ImGui.OpenPopup(L.T("Unsaved"));
            _openConfirm = false;
        }
        using (WindowThemeRuntime.Push(L.T("Unsaved"), "unsaved"))
        if (ImGui.BeginPopupModal(L.T("Unsaved")) != 0)
        {
            WindowThemeRuntime.DrawBackground();
            ImGui.TextUnformatted(L.T("SavePrompt"));
            bool save = ImGui.Button(L.T("Save"), default) != 0;
            ImGui.SameLine();
            bool discard = ImGui.Button(L.T("Discard"), default) != 0;
            ImGui.SameLine();
            bool cancel = ImGui.Button(L.T("Cancel"), default) != 0;
            if (save || discard || cancel)
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            if (save) Save(completed: FinishConfirmation);
            else if (discard || cancel) FinishConfirmation(discard);
        }
        if (_openError)
        {
            ImGui.OpenPopup(L.T("Error"));
            _openError = false;
        }
        using (WindowThemeRuntime.Push(L.T("Error"), "error"))
        if (ImGui.BeginPopupModal(L.T("Error")) != 0)
        {
            WindowThemeRuntime.DrawBackground();
            ImGui.TextUnformatted(_error);
            if (ImGui.Button(L.T("Ok"), default) != 0)
            {
                _error = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
    }

    private void FinishConfirmation(bool proceed)
    {
        Action? action = _pending;
        _pending = null;
        if (proceed)
            action?.Invoke();
    }

    private string ChartFileName => Path.GetFileName(_document.Path) ?? L.T("Untitled");
    private string UnsavedChartMarker =>
        _document.Modified || _branchMain?.Modified == true || _branchEditor?.Modified == true ? " *" : "";

    private void UpdateTitle()
    {
        string branch = ActiveBranch is { } active ? $" — {active.Name}" : "";
        string title = $"SharpFAI Editor — {ChartFileName}{branch}{UnsavedChartMarker}";
        if (Title != title)
            Title = title;
    }

    private void FeedMouse()
    {
#if !ANDROID
        ReleaseRemoteInput();
        ImGuiIO* io = ImGui.GetIO();
        ImGuiIO.AddMousePosEvent(io, MouseState.X, MouseState.Y);
        ImGuiIO.AddMouseButtonEvent(io, 0, (byte)(MouseState.IsButtonDown(MouseButton.Left) ? 1 : 0));
        ImGuiIO.AddMouseButtonEvent(io, 1, (byte)(MouseState.IsButtonDown(MouseButton.Right) ? 1 : 0));
        ImGuiIO.AddMouseButtonEvent(io, 2, (byte)(MouseState.IsButtonDown(MouseButton.Middle) ? 1 : 0));
#endif
    }

    private void FeedKey(KeyboardKeyEventArgs e, bool down)
    {
        if (down && !e.IsRepeat && e.Key == Keys.Space)
            _spacePressModifiers = e.Modifiers;
        ImGuiIO* io = ImGui.GetIO();
        ImGuiIO.AddKeyEvent(io, ImGuiKey.ImGuiMod_Ctrl, (byte)(e.Control ? 1 : 0));
        ImGuiIO.AddKeyEvent(io, ImGuiKey.ImGuiMod_Shift, (byte)(e.Shift ? 1 : 0));
        ImGuiIO.AddKeyEvent(io, ImGuiKey.ImGuiMod_Alt, (byte)(e.Alt ? 1 : 0));
        ImGuiIO.AddKeyEvent(io, ImGuiKey.ImGuiMod_Super, (byte)(e.Modifiers.HasFlag(KeyModifiers.Super) ? 1 : 0));
        ImGuiKey key = e.Key switch
        {
            >= Keys.A and <= Keys.Z => (ImGuiKey)((int)ImGuiKey.ImGuiKey_A + (e.Key - Keys.A)),
            >= Keys.D0 and <= Keys.D9 => (ImGuiKey)((int)ImGuiKey.ImGuiKey_0 + (e.Key - Keys.D0)),
            Keys.Left => ImGuiKey.ImGuiKey_LeftArrow, Keys.Right => ImGuiKey.ImGuiKey_RightArrow,
            Keys.Up => ImGuiKey.ImGuiKey_UpArrow, Keys.Down => ImGuiKey.ImGuiKey_DownArrow,
            Keys.LeftBracket => ImGuiKey.ImGuiKey_LeftBracket, Keys.RightBracket => ImGuiKey.ImGuiKey_RightBracket,
            Keys.Semicolon => ImGuiKey.ImGuiKey_Semicolon,
            Keys.Minus => ImGuiKey.ImGuiKey_Minus, Keys.Equal => ImGuiKey.ImGuiKey_Equal,
            Keys.Comma => ImGuiKey.ImGuiKey_Comma, Keys.Period => ImGuiKey.ImGuiKey_Period,
            Keys.Slash => ImGuiKey.ImGuiKey_Slash, Keys.GraveAccent => ImGuiKey.ImGuiKey_GraveAccent,
            Keys.KeyPadSubtract => ImGuiKey.ImGuiKey_KeypadSubtract, Keys.KeyPadAdd => ImGuiKey.ImGuiKey_KeypadAdd,
            Keys.KeyPadEnter => ImGuiKey.ImGuiKey_KeypadEnter,
            Keys.F5 => ImGuiKey.ImGuiKey_F5, Keys.F7 => ImGuiKey.ImGuiKey_F7,
            Keys.Home => ImGuiKey.ImGuiKey_Home, Keys.End => ImGuiKey.ImGuiKey_End,
            Keys.Delete => ImGuiKey.ImGuiKey_Delete, Keys.Backspace => ImGuiKey.ImGuiKey_Backspace,
            Keys.Tab => ImGuiKey.ImGuiKey_Tab, Keys.Enter => ImGuiKey.ImGuiKey_Enter,
            Keys.Escape => ImGuiKey.ImGuiKey_Escape, Keys.Space => ImGuiKey.ImGuiKey_Space,
            Keys.LeftControl => ImGuiKey.ImGuiKey_LeftCtrl, Keys.RightControl => ImGuiKey.ImGuiKey_RightCtrl,
            Keys.LeftShift => ImGuiKey.ImGuiKey_LeftShift, Keys.RightShift => ImGuiKey.ImGuiKey_RightShift,
            Keys.LeftAlt => ImGuiKey.ImGuiKey_LeftAlt, Keys.RightAlt => ImGuiKey.ImGuiKey_RightAlt,
            _ => ImGuiKey.ImGuiKey_None
        };
        if (key != ImGuiKey.ImGuiKey_None)
            ImGuiIO.AddKeyEvent(io, key, (byte)(down ? 1 : 0));
    }

}
