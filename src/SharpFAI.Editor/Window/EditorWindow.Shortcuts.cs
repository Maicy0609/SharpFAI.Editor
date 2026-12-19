using ImGui4NET;
using SharpFAI.Player;
using Newtonsoft.Json.Linq;
using OpenTK.Windowing.GraphicsLibraryFramework;
using SharpFAI.Editor.Canvas;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player.Desktop;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private int? _rangeAnchor;
    private bool _hasFloorSelection = true;
    private PlaybackRate? _queuedRateShortcut;
    private KeyModifiers? _spacePressModifiers;
    private float _uiScale = 1;
    private float _arbitraryAngle = 180;
    private string _commentSearch = "";
    private bool _openFindComment;
    private bool _shortcutsToggleRequested;
    private EditorDocument.TileClipboard? _tileClipboard;
    private JObject[]? _decorationClipboard;

    private (int First, int Last) FloorRange =>
        (Math.Min(_rangeAnchor ?? _floor, _floor), Math.Max(_rangeAnchor ?? _floor, _floor));

    private bool ShortcutContextBlocked => _playbackView == PlaybackView.Manual || ShortcutOverlayOpen;

    private bool ShortcutOverlayOpen => _settingsWindow.IsOpen || _audioCalibration?.IsOpen == true ||
        _pending is not null || _error is not null || _openFindFloor || _openFindComment ||
        ImGui.IsPopupOpen((string?)null, (int)ImGuiPopupFlags.ImGuiPopupFlags_AnyPopupId |
            (int)ImGuiPopupFlags.ImGuiPopupFlags_AnyPopupLevel) != 0;

    private void ApplyViewShortcuts()
    {
#if ANDROID
        // Android hardware keys arrive through the ImGui backend, bypassing FeedEditorKey.
        var io = ImGui.GetIO();
        if (io->KeyAlt != 0 && io->KeyCtrl == 0 && io->KeySuper == 0 && Pressed(ImGuiKey.ImGuiKey_H))
        {
            if (io->KeyShift != 0) _shortcutsToggleRequested = true;
            else _canvasOnlyToggleRequested = true;
        }
#endif
        if (_canvasOnlyToggleRequested)
        {
            _canvasOnlyToggleRequested = false;
            if (_canvasOnly || !ShortcutOverlayOpen)
                SetCanvasOnly(!_canvasOnly);
        }
        if (_shortcutsToggleRequested)
        {
            _shortcutsToggleRequested = false;
            if (!_canvasOnly && !ShortcutOverlayOpen)
                _showShortcuts = !_showShortcuts;
        }
    }

    private void ApplyPlaybackShortcuts(KeyModifiers? spaceModifiers)
    {
        PlaybackRate? rate = _queuedRateShortcut;
        _queuedRateShortcut = null;
        if (ShortcutOverlayOpen || _freeAngle || WidgetOwnsKeyboard())
            return;
        if (spaceModifiers is { } chord)
        {
            if (_multiTrackWindowFocused)
            {
                if ((chord & (KeyModifiers.Shift | KeyModifiers.Alt)) == 0 &&
                    _multiTrackCanToggle && _multiTrackPreview is { } preview &&
                    (_applicationSettings.AllowSpacePause || !preview.IsPlaying))
                    ToggleMultiTrackPlayback(preview);
                return;
            }
            if (_playbackView == PlaybackView.Manual)
            {
                if (_applicationSettings.AllowSpacePause && HasCurrentPlayback)
                    _playback!.TogglePlay();
                return;
            }
            if ((chord & (KeyModifiers.Control | KeyModifiers.Super)) != 0)
                rate = PlaybackRate.Configured;
            else if ((chord & (KeyModifiers.Shift | KeyModifiers.Alt)) == KeyModifiers.Shift)
            {
                if (!_canvasOnly && _playbackView != PlaybackView.Auto)
                {
                    WithActiveTrack(() =>
                    {
                        if (!_inspectDecoration && _hasFloorSelection && _rangeAnchor is null)
                            InsertFullSpin();
                    });
                }
                return;
            }
            else if ((chord & KeyModifiers.Alt) == 0 && ImGui.IsAnyItemActive() == 0)
                rate = PlaybackRate.Normal;
            if (!_applicationSettings.AllowSpacePause && PlaybackCanPause)
                return;
        }
        if (!_multiTrackWindowFocused && rate is { } playbackRate)
            StartFromShortcut(playbackRate);
    }

    private static bool WidgetOwnsKeyboard()
    {
        ImGuiContext* context = ImGui.GetCurrentContext();
        return context->ActiveId != 0 &&
            (WindowInputMethod.HasTextFocus(context) ||
             context->ActiveIdSource != ImGuiInputSource.ImGuiInputSource_Mouse);
    }

    private void HandleShortcuts()
    {
        ImGuiIO* io = ImGui.GetIO();
        if (ShortcutContextBlocked || _freeAngle)
            return;
        if (BranchEditTarget is null && _showTimeline && _chartTimeline.HandleCameraCurveKeys(HasTimelineSnapshot))
            return;
        if (io->WantTextInput != 0 || ImGui.IsAnyItemActive() != 0)
            return;

        bool shift = io->KeyShift != 0;
        bool alt = io->KeyAlt != 0;
        if (_canvasOnly)
        {
            if (!shift && !alt && io->KeyCtrl == 0 && io->KeySuper == 0 && Pressed(ImGuiKey.ImGuiKey_P))
                _queuedRateShortcut = PlaybackRate.Normal;
            return;
        }
        if (BranchEditTarget is null && _showSceneView && _sceneHovered && _playbackView == PlaybackView.Edit && !shift && !alt &&
            io->KeyCtrl == 0 && io->KeySuper == 0 && Pressed(ImGuiKey.ImGuiKey_F))
        {
            _sceneFocus = true;
            return;
        }
        if (io->KeyCtrl != 0 || io->KeySuper != 0)
        {
            HandleControlShortcuts(shift, alt);
            return;
        }
        if (alt)
        {
            if (Pressed(ImGuiKey.ImGuiKey_Semicolon)) OpenFindFloor();
            if (Pressed(ImGuiKey.ImGuiKey_F)) _openFindComment = true;
            WithActiveTrack(() =>
            {
                if (!_document.IsBranchDocument && Pressed(ImGuiKey.ImGuiKey_B)) ToggleBookmark();
                if (Pressed(ImGuiKey.ImGuiKey_LeftArrow)) JumpToBookmark(previous: true);
                if (Pressed(ImGuiKey.ImGuiKey_RightArrow)) JumpToBookmark(previous: false);
                if (_document.IsBranchDocument)
                {
                    if (Pressed(ImGuiKey.ImGuiKey_Comma)) TransformSelection(new(_applicationSettings.TrackRotationStep));
                    if (Pressed(ImGuiKey.ImGuiKey_Period)) TransformSelection(new(-_applicationSettings.TrackRotationStep));
                }
            });
            if (Pressed(ImGuiKey.ImGuiKey_A)) SetManualPlayMode(!_manualPlay);
            if (Pressed(ImGuiKey.ImGuiKey_N)) SetNoFail(!_noFail);
            return;
        }

        if (Pressed(ImGuiKey.ImGuiKey_P))
        {
            _queuedRateShortcut = PlaybackRate.Normal;
            return;
        }
        WithActiveTrack(() => HandleTrackShortcuts(shift));
    }

    private void HandleTrackShortcuts(bool shift)
    {
        if (Pressed(ImGuiKey.ImGuiKey_LeftBracket)) ChangeEventPage(-1, shift);
        if (Pressed(ImGuiKey.ImGuiKey_RightBracket)) ChangeEventPage(1, shift);
        if (Pressed(ImGuiKey.ImGuiKey_UpArrow)) { if (shift) CycleEventInstance(-1); else CycleEvent(-1); }
        if (Pressed(ImGuiKey.ImGuiKey_DownArrow)) { if (shift) CycleEventInstance(1); else CycleEvent(1); }
        if (Pressed(ImGuiKey.ImGuiKey_LeftArrow)) MoveFloorSelection((shift ? _floor : FloorRange.First) - 1, shift);
        if (Pressed(ImGuiKey.ImGuiKey_RightArrow)) MoveFloorSelection((shift ? _floor : FloorRange.Last) + 1, shift);
        if (Pressed(ImGuiKey.ImGuiKey_Home)) MoveFloorSelection(0, shift);
        if (Pressed(ImGuiKey.ImGuiKey_End)) MoveFloorSelection(_document.LastFloor, shift);
        if (Pressed(ImGuiKey.ImGuiKey_Minus) || Pressed(ImGuiKey.ImGuiKey_KeypadSubtract)) ZoomByKey(-1);
        if (Pressed(ImGuiKey.ImGuiKey_Equal) || Pressed(ImGuiKey.ImGuiKey_KeypadAdd)) ZoomByKey(1);
        if (_playbackView == PlaybackView.Auto)
            return;
        if (Pressed(ImGuiKey.ImGuiKey_Escape))
        {
            if (_document.IsBranchDocument)
            {
                _hasFloorSelection = false;
                _rangeAnchor = null;
            }
            else if (_playbackView == PlaybackView.Edit)
                CancelFloorSelection();
            return;
        }
        if (Pressed(ImGuiKey.ImGuiKey_Delete)) DeleteSelection(backwards: false);
        if (Pressed(ImGuiKey.ImGuiKey_Backspace)) DeleteSelection(backwards: true);

        if (_document.IsBranchDocument)
        {
            if (Pressed(ImGuiKey.ImGuiKey_Comma)) TransformSelection(new(90));
            if (Pressed(ImGuiKey.ImGuiKey_Period)) TransformSelection(new(-90));
            if (Pressed(ImGuiKey.ImGuiKey_Slash)) TransformSelection(new(180));
        }

        if (_inspectDecoration || !_hasFloorSelection || _rangeAnchor is not null)
            return;

        int number = PressedNumber();
        if (number >= 0)
        {
            string[] events = AvailableEvents().ToArray();
            if (number < events.Length)
                ActivatePaletteEvent(events[number]);
            return;
        }
        if (Pressed(ImGuiKey.ImGuiKey_Tab)) { InsertTile(999); return; }
        if (Pressed(ImGuiKey.ImGuiKey_Enter) || Pressed(ImGuiKey.ImGuiKey_KeypadEnter))
        {
            if (_showArbitraryAngle)
                InsertArbitraryAngle();
            return;
        }
        if (Pressed(ImGuiKey.ImGuiKey_F5)) { InsertPolygon(5, shift); return; }
        if (Pressed(ImGuiKey.ImGuiKey_F7)) { InsertPolygon(7, shift); return; }
        foreach (var direction in Directions)
            if (Pressed(direction.Key)) { EditTileInDirection(direction.AngleFor(FineDirections)); return; }
        if (Pressed(ImGuiKey.ImGuiKey_X)) EditTileInDirection(270);
    }

    private void HandleControlShortcuts(bool shift, bool alt)
    {
        if (Pressed(ImGuiKey.ImGuiKey_N)) NewLevel();
        if (Pressed(ImGuiKey.ImGuiKey_O))
        {
            if (shift) OpenLastChart();
            else Confirm(Open);
        }
        if (Pressed(ImGuiKey.ImGuiKey_S)) Save(shift);
        if (shift && BranchEditTarget is null && Pressed(ImGuiKey.ImGuiKey_B)) CreateBranchFromSelection();
        if (shift && Pressed(ImGuiKey.ImGuiKey_M)) _showBranches = true;
        if (Pressed(ImGuiKey.ImGuiKey_Z)) ExecuteTrackEdit(shift ? TrackEditCommand.Redo : TrackEditCommand.Undo);
        if (Pressed(ImGuiKey.ImGuiKey_Y)) ExecuteTrackEdit(TrackEditCommand.Redo);
        if (Pressed(ImGuiKey.ImGuiKey_Q)) RequestClose();
        if (Pressed(ImGuiKey.ImGuiKey_F)) { if (shift) OpenFindFloor(); else _showBrickNumbers = !_showBrickNumbers; }
        if (Pressed(ImGuiKey.ImGuiKey_P)) _queuedRateShortcut = PlaybackRate.Half;
        if (Pressed(ImGuiKey.ImGuiKey_Minus)) ScaleUi(-0.1f);
        if (Pressed(ImGuiKey.ImGuiKey_Equal)) ScaleUi(0.1f);
        if (!shift && !alt)
        {
            if (Pressed(ImGuiKey.ImGuiKey_C)) ExecuteTrackEdit(TrackEditCommand.Copy);
            if (Pressed(ImGuiKey.ImGuiKey_X)) ExecuteTrackEdit(TrackEditCommand.Cut);
            if (Pressed(ImGuiKey.ImGuiKey_V)) ExecuteTrackEdit(TrackEditCommand.Paste);
        }
        WithActiveTrack(() => HandleTrackControlShortcuts(shift, alt));
    }

    private void HandleTrackControlShortcuts(bool shift, bool alt)
    {
        if (Pressed(ImGuiKey.ImGuiKey_LeftArrow)) MoveFloorSelection(0, shift, center: !shift);
        if (Pressed(ImGuiKey.ImGuiKey_RightArrow)) MoveFloorSelection(_document.LastFloor, shift, center: !shift);

        int number = PressedNumber();
        int[] categories = AvailableCategories().ToArray();
        if (!shift && !alt && number >= 0 && number < categories.Length)
            SelectCategory(categories[number]);
        if (shift || alt)
        {
            if (Pressed(ImGuiKey.ImGuiKey_C)) CopySelection(events: true, allOfType: alt, cut: false);
            if (Pressed(ImGuiKey.ImGuiKey_X)) CopySelection(events: true, allOfType: alt, cut: true);
            if (Pressed(ImGuiKey.ImGuiKey_V)) PasteSelection(events: shift, includeDecorations: !alt);
        }
        if (Pressed(ImGuiKey.ImGuiKey_D) && _inspectDecoration)
            _document.PasteDecorations(_selectedDecorations);
        if (!alt && Pressed(ImGuiKey.ImGuiKey_L))
        {
            if (_inspectDecoration)
                _document.SetDecorationLocks(_selectedDecorations,
                    _selectedDecorations.Any(item => item.Value<bool?>("locked") != true));
            else
                TransformSelection(shift ? TrackTransform.VerticalFlip : TrackTransform.HorizontalFlip);
        }
        if (!alt || _applicationSettings.FineTrackRotation || _document.IsBranchDocument)
        {
            double step = alt ? _applicationSettings.TrackRotationStep : 90;
            if (Pressed(ImGuiKey.ImGuiKey_Comma)) TransformSelection(new(step));
            if (Pressed(ImGuiKey.ImGuiKey_Period)) TransformSelection(new(-step));
        }
        if (Pressed(ImGuiKey.ImGuiKey_Slash)) TransformSelection(new(180));
        if (_hasFloorSelection && !_inspectDecoration)
        {
            int first = FloorRange.First;
            if (Pressed(ImGuiKey.ImGuiKey_Delete))
                DeleteFloorRange(first + 1, _document.LastFloor, first);
            if (Pressed(ImGuiKey.ImGuiKey_Backspace))
                DeleteFloorRange(1, first, 0);
        }
    }

    private static int PressedNumber()
    {
        for (int i = 0; i < 10; i++)
            if (Pressed((ImGuiKey)((int)ImGuiKey.ImGuiKey_0 + ((i + 1) % 10))))
                return i;
        return -1;
    }

    private IEnumerable<string> AvailableEvents() => PaletteEvents().Where(type =>
        BranchEventRules.AllowsEventOnFloor(_document.IsBranchDocument, _floor,
            _catalog.Find(type)?.AllowFirstFloor == true, type));

    private IEnumerable<int> AvailableCategories() => Enumerable.Range(0, _catalog.Categories.Length)
        .Where(index => _catalog.Categories[index].Events.Any(type =>
            BranchEventRules.AllowsEventOnFloor(_document.IsBranchDocument, _floor,
                _catalog.Find(type)?.AllowFirstFloor == true, type)));

    private void MoveFloorSelection(int floor, bool extend, bool center = true)
    {
        int? anchor = _hasFloorSelection ? _rangeAnchor ?? _floor : null;
        SelectFloor(floor, center);
        if (_document.IsBranchDocument)
            _preserveBranchSelectionView = !center;
        if (extend && anchor != _floor)
            _rangeAnchor = anchor;
    }

    private void CopySelection(bool events, bool allOfType, bool cut)
    {
        if (_inspectDecoration)
        {
            if (events || _selectedDecorations.Count == 0) return;
            _decorationClipboard = _document.Decorations.OfType<JObject>().Where(_selectedDecorations.Contains)
                .Select(item => (JObject)item.DeepClone()).ToArray();
            _tileClipboard = null;
            if (cut) DeleteSelection(backwards: true);
            return;
        }
        if (!_hasFloorSelection)
            return;
        var (first, last) = FloorRange;
        if (events && first != last)
            return;
        _decorationClipboard = null;
        if (events || first == last)
        {
            if (!events)
            {
                _tileClipboard = _document.CopyTiles(first, first);
                if (cut) _document.CutTileContents(first, _document.Events(first), includeDecorations: true);
                return;
            }

            var source = _document.Events(first);
            var instances = source.Where(item => EditorDocument.Type(item) == _eventType).ToArray();
            var selected = _eventType is null ? source : allOfType ? instances : instances.Skip(_eventPage).Take(1).ToArray();
            JObject[] copies = selected.Select(item =>
            {
                JObject copy = (JObject)item.DeepClone();
                copy["floor"] = 0;
                return copy;
            }).ToArray();
            _tileClipboard = new([_document.IncomingAngle(first)], copies, [], first, _document.LastFloor);
            if (cut) _document.CutTileContents(first, selected, includeDecorations: false);
            return;
        }
        _tileClipboard = _document.CopyTiles(first, last);
        if (cut && first > 0)
            DeleteFloorRange(first, last, first - 1);
    }

    private void PasteSelection(bool events, bool includeDecorations)
    {
        var (first, last) = FloorRange;
        if (_decorationClipboard is { } decorations)
        {
            if (_document.IsBranchDocument || events || decorations.Length == 0) return;
            if (_hasFloorSelection && !_inspectDecoration)
                _document.PasteDecorationsOnTiles(decorations, first, last);
            else
                _document.PasteDecorations(decorations);
            return;
        }
        if (_inspectDecoration || !_hasFloorSelection || _tileClipboard is not { } clipboard)
            return;
        if (events)
        {
            _document.PasteTileContents(first, last, clipboard, includeDecorations, overwrite: false, catalog: _catalog);
            return;
        }
        if (!_document.IsBranchDocument && _pathLocked && !clipboard.IsSingle)
            return;
        if (_document.PasteTiles(first, last, clipboard, includeDecorations, _catalog) is not int selected)
            return;
        if (!_document.IsBranchDocument && !clipboard.IsSingle)
            _pendingTiles.Clear();
        SelectFloor(selected, true);
        if (clipboard.IsSingle && _document.Events(selected).FirstOrDefault() is { } pasted)
        {
            _eventType = EditorDocument.Type(pasted);
            _eventPage = 0;
        }
    }

    private void DeleteFloorRange(int first, int last, int select, bool center = false)
    {
        if ((!_document.IsBranchDocument && _pathLocked) || first < 1 || last > _document.LastFloor || first > last)
            return;
        if (!_document.IsBranchDocument) _pendingTiles.Clear();
        _document.DeleteTiles(first, last);
        SelectFloor(select, center);
    }

    private void TransformSelection(TrackTransform transform)
    {
        if (!_hasFloorSelection || _inspectDecoration || (!_document.IsBranchDocument && _pathLocked))
            return;
        if (!_document.IsBranchDocument) _pendingTiles.Clear();
        var (first, last) = FloorRange;
        _document.TransformTiles(first, last, transform.Angle, _applicationSettings.SyncTrackEventPositions ? transform : null);
    }

    private void CycleEventInstance(int direction)
    {
        string? initialType = _eventType;
        int previous = _eventPage;
        ChangeEventPage(direction, false);
        if (previous == _eventPage)
        {
            CycleEvent(direction);
            if (direction < 0 && _eventType != initialType)
                ChangeEventPage(1, true);
        }
    }

    private void ZoomByKey(int direction)
    {
        if (_playback is { Level: not null } renderer)
            renderer.Zoom(direction, new(renderer.Camera.ViewportWidth * 0.5f, renderer.Camera.ViewportHeight * 0.5f));
    }

    private void ScaleUi(float change)
    {
        ApplyUiScale(_uiScale + change);
    }

    private void ApplyUiScale(float scale)
    {
        _uiScale = Math.Clamp(scale, 0.75f, 2f);
        if (ImGui.GetCurrentContext() == null)
            return;
        ImGui.GetStyle()->FontScaleMain = _uiScale;
        ImGui.GetStyle()->ScrollbarSize = Math.Max(18f * UiScale * _uiScale, 18f);
        ImGui.GetStyle()->GrabMinSize = Math.Max(10f * UiScale * _uiScale, 10f);
    }

    private void InsertArbitraryAngle()
    {
        if (!float.IsFinite(_arbitraryAngle))
            return;
        bool reverse = _document.IsReversedAt(_floor);
        double delta = (180 - _arbitraryAngle) * (reverse ? -1 : 1);
        EditTileInDirection((_document.IncomingAngle(_floor) + delta + 360) % 360);
    }

    private void InsertPolygon(int sides, bool reverse)
    {
        double heading = _document.IncomingAngle(_floor);
        double turn = (reverse ? -1 : 1) * 360.0 / sides;
        double[] angles = new double[sides];
        for (int i = 0; i < sides; i++)
        {
            heading = (heading + turn + 360) % 360;
            angles[i] = heading;
        }
        InsertTiles(angles);
    }

    private void DrawFindComment()
    {
        string popup = L.T("FindComment") + "###find-comment";
        if (_openFindComment)
        {
            ImGui.OpenPopup(popup);
            _openFindComment = false;
        }
        using var theme = WindowThemeRuntime.Push(popup);
        if (ImGui.BeginPopupModal(popup) == 0)
            return;
        WindowThemeRuntime.DrawBackground();
        WithActiveTrack(DrawFindCommentContents);
        ImGui.EndPopup();
    }

    private void DrawFindCommentContents()
    {
        if (EditText("##comment-search", L.T("SearchComment"), _commentSearch, true) is { } search)
            _commentSearch = search;
        if (ImGui.BeginChild("##comments", WidgetDraw.V2(340, 195)) != 0)
        {
            int i = 0;
            foreach (JObject comment in _document.ActionsOfType("EditorComment"))
            {
                string text = comment.Value<string>("comment") ?? comment.Value<string>("text") ?? "";
                if (!text.Contains(_commentSearch, StringComparison.OrdinalIgnoreCase))
                    continue;
                int floor = EditorDocument.Floor(comment);
                ImGui.PushID(i++);
                if (ImGui.Selectable($"{floor}: {text}", 0, 0, default) != 0)
                {
                    SelectFloor(floor, true);
                    ImGui.CloseCurrentPopup();
                }
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
        if (ImGui.Button(L.T("Close"), default) != 0 || Pressed(ImGuiKey.ImGuiKey_Escape))
            ImGui.CloseCurrentPopup();
    }

    private void ToggleBookmark()
    {
        if (!_hasFloorSelection || _inspectDecoration)
            return;
        JObject? existing = _document.Events(_floor).FirstOrDefault(item => EditorDocument.Type(item) == "Bookmark");
        if (existing is not null) _document.Remove(existing);
        else AddEvent("Bookmark");
    }

    private void JumpToBookmark(bool previous)
    {
        var indices = _document.ActionsOfType("Bookmark").Where(Enabled).Select(EditorDocument.Floor);
        int next = previous ? indices.Where(index => index < _floor).DefaultIfEmpty(_floor).Max() :
            indices.Where(index => index > _floor).DefaultIfEmpty(_floor).Min();
        SelectFloor(next, true);
    }

    private void StartFromShortcut(PlaybackRate rate = PlaybackRate.Normal)
    {
        if (_playbackView == PlaybackView.Edit && BranchEditTarget is { } branch)
        {
            int floor = _branchHasFloorSelection ? BranchFloorRange.First : 0;
            SwitchPlaybackView(PlaybackView.Auto, rate, branchStart: (branch, floor));
            return;
        }
        bool fromStart = _rangeAnchor.HasValue || _playbackView == PlaybackView.Edit &&
            (_inspectDecoration ? rate == PlaybackRate.Configured : !_hasFloorSelection);
        TogglePlaybackTransport(rate, fromStart ? 0 : null);
    }

    private void SetManualPlayMode(bool enabled)
    {
        _manualPlay = enabled;
        if (_playbackView is PlaybackView.Auto or PlaybackView.Manual)
        {
            if (_startPlayback || _playback?.IsPlaying == true)
                SwitchPlaybackView(SelectedPlaybackMode, _playbackRate);
            else
                PauseToPreview();
        }
    }

    private void SetNoFail(bool enabled)
    {
        _noFail = enabled;
        if (_playback is { } renderer)
            renderer.PlaySession.NoFail = enabled;
    }
}
