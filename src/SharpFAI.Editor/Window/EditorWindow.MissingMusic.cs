using ImGui4NET;
using Newtonsoft.Json.Linq;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player;
using SharpFAI.Player.Engine;

namespace SharpFAI.Editor;

internal sealed partial class EditorWindow
{
    private const string MissingMusicPopup = "###missing-music";
    private readonly record struct MusicReference(EditorDocument Document, string SourcePath, string? Filename)
    {
        internal static MusicReference Read(EditorDocument document) => new(document, document.PlaybackPath,
            document.Settings["songFilename"] is JValue { Value: string filename } ? filename : null);
    }

    private MusicReference? _checkedMusicReference;
    private MusicReference? _missingMusicReference;
    private Task<string[]>? _missingMusicSearch;
    private CancellationTokenSource? _missingMusicSearchCancellation;
    private string[] _missingMusicCandidates = [];
    private int _selectedMissingMusic = -1;
    private bool _openMissingMusicPopup;
    private bool _closeMissingMusicPopup;
    private bool _missingMusicPickerOpen;
    private string? _missingMusicError;

    private void CheckMissingMusic(EditorDocument document, LevelRenderer renderer)
    {
        if (_applicationSettings.SkipAudio)
            return;

        var reference = MusicReference.Read(document);
        if (_checkedMusicReference == reference)
            return;

        _checkedMusicReference = reference;
        // An empty declaration intentionally means this chart has no music.
        if (!MissingMusicResolution.ShouldPrompt(reference.Filename, renderer.AudioSources.MusicPath))
            return;

        CancelMissingMusicSearch();
        _missingMusicReference = reference;
        _missingMusicError = null;
        _closeMissingMusicPopup = false;
        _missingMusicCandidates = [];
        _selectedMissingMusic = -1;
        _missingMusicSearchCancellation = new();
        var token = _missingMusicSearchCancellation.Token;
        _missingMusicSearch = Task.Run(() => MissingMusicResolution.FindCandidates(reference.SourcePath, token), token);
        _openMissingMusicPopup = true;
        SetCanvasOnly(false);
        if (_playbackView != PlaybackView.Edit)
            PauseToPreview();
    }

    private unsafe void DrawMissingMusicPrompt()
    {
        string title = L.T("MissingMusicTitle") + MissingMusicPopup;
        if (_openMissingMusicPopup)
        {
            if (_missingMusicReference == MusicReference.Read(_document))
                ImGui.OpenPopup(title);
            _openMissingMusicPopup = false;
        }

        if (ImGui.IsPopupOpen(title, 0) == 0)
            return;

        var viewport = ImGui.GetMainViewport();
        float width = Math.Min(640 * _uiScale * UiScale, Math.Max(200, viewport->WorkSize.x - 32));
        ImGui.SetNextWindowPos(WidgetDraw.V2(viewport->WorkPos.x + viewport->WorkSize.x * .5f,
            viewport->WorkPos.y + viewport->WorkSize.y * .5f), (int)ImGuiCond.ImGuiCond_Appearing, WidgetDraw.V2(.5f, .5f));
        ImGui.SetNextWindowSize(WidgetDraw.V2(width, 0), (int)ImGuiCond.ImGuiCond_Always);
        bool open = true;
        using var theme = WindowThemeRuntime.Push(title);
        if (ImGui.BeginPopupModal(title, ref open,
                (int)(ImGuiWindowFlags.ImGuiWindowFlags_AlwaysAutoResize |
                    ImGuiWindowFlags.ImGuiWindowFlags_NoResize |
                    ImGuiWindowFlags.ImGuiWindowFlags_NoSavedSettings)) == 0)
        {
            if (!open) DismissMissingMusic();
            return;
        }

        WindowThemeRuntime.DrawBackground();
        if (_closeMissingMusicPopup || _missingMusicReference is not { } reference ||
            reference != MusicReference.Read(_document))
        {
            DismissMissingMusic();
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().x);
        ImGui.TextUnformatted(L.F("MissingMusicMessage", reference.Filename ?? string.Empty));
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        if (_missingMusicSearch is { IsCompleted: true } search)
        {
            if (search.IsCompletedSuccessfully)
                _missingMusicCandidates = search.Result;
            else if (search.Exception is { } error)
                _missingMusicError = error.GetBaseException().Message;
            CancelMissingMusicSearch();
        }

        if (_missingMusicSearch is not null)
            ImGui.TextWrapped(L.T("MissingMusicSearching"));
        else if (_missingMusicCandidates.Length == 0)
            ImGui.TextWrapped(L.T("MissingMusicNoCandidates"));
        else
        {
            ImGui.TextWrapped(L.T("MissingMusicCandidates"));
            float rowHeight = Math.Max(ImGui.GetFrameHeight(), 36 * UiScale * _uiScale);
            float height = Math.Min(Math.Min(6, _missingMusicCandidates.Length) * (rowHeight + ImGui.GetStyle()->ItemSpacing.y),
                Math.Max(rowHeight, viewport->WorkSize.y * .4f));
            if (ImGui.BeginChild("##music-candidates", WidgetDraw.V2(0, height), (int)ImGuiChildFlags.ImGuiChildFlags_Borders) != 0)
            {
                string directory = Path.GetDirectoryName(reference.SourcePath)!;
                for (int i = 0; i < _missingMusicCandidates.Length; i++)
                {
                    if (ImGui.Selectable($"##music-candidate-{i}", (byte)(_selectedMissingMusic == i ? 1 : 0),
                            (int)ImGuiSelectableFlags.ImGuiSelectableFlags_NoAutoClosePopups, WidgetDraw.V2(0, rowHeight)) != 0)
                        _selectedMissingMusic = i;
                    // Filenames may contain ImGui label markers such as ##; draw them literally.
                    var min = ImGui.GetItemRectMin();
                    ImDrawList.AddText(ImGui.GetWindowDrawList(), WidgetDraw.V2(min.x + 4,
                        min.y + (rowHeight - ImGui.GetTextLineHeight()) * .5f), WidgetDraw.ThemeColor(ImGuiCol.ImGuiCol_Text),
                        Path.GetRelativePath(directory, _missingMusicCandidates[i]));
                    WidgetDraw.ItemTooltip(_missingMusicCandidates[i]);
                }
            }
            ImGui.EndChild();
        }

        if (_missingMusicError is not null)
            ImGui.TextWrapped(_missingMusicError);
        ImGui.Spacing();
        bool selected = (uint)_selectedMissingMusic < (uint)_missingMusicCandidates.Length;
        ImGui.BeginDisabled((byte)(selected ? 0 : 1));
        if (ImGui.Button(L.T("MissingMusicUseSelected"), default) != 0 && selected)
            UseMissingMusic(reference, _missingMusicCandidates[_selectedMissingMusic]);
        ImGui.EndDisabled();
        ContinueToolbar(ButtonWidth(L.T("MissingMusicBrowse")));
        if (ImGui.Button(L.T("MissingMusicBrowse"), default) != 0)
            ChooseMissingMusic(reference);
        ContinueToolbar(ButtonWidth(L.T("Cancel")));
        bool dismiss = ImGui.Button(L.T("Cancel"), default) != 0 || !open ||
            !_missingMusicPickerOpen && Pressed(ImGuiKey.ImGuiKey_Escape);
        if (dismiss || _closeMissingMusicPopup)
        {
            DismissMissingMusic();
            ImGui.CloseCurrentPopup();
        }
        // Android's asynchronous picker must be drawn inside the parent modal.
        ApplicationFileDialogs.DrawOverlay?.Invoke();
        ImGui.EndPopup();
    }

    private void ChooseMissingMusic(MusicReference reference)
    {
        if (_missingMusicPickerOpen) return;
        _missingMusicPickerOpen = true;
        try
        {
            if (!ApplicationFileDialogs.Show(new(L.T("MissingMusicBrowse"),
                    LevelAudioLocator.AudioExtensions.Select(extension => extension.TrimStart('.')).ToArray(),
                    InitialDirectory: Path.GetDirectoryName(reference.SourcePath)), path =>
                {
                    _missingMusicPickerOpen = false;
                    if (!string.IsNullOrWhiteSpace(path))
                        UseMissingMusic(reference, path);
                }))
            {
                _missingMusicPickerOpen = false;
                _missingMusicError = L.T("FileDialogUnavailable");
            }
        }
        catch (Exception error)
        {
            _missingMusicPickerOpen = false;
            _missingMusicError = error.Message;
        }
    }

    private void UseMissingMusic(MusicReference reference, string path)
    {
        if (_missingMusicReference != reference || reference != MusicReference.Read(_document))
            return;
        try
        {
            if (!File.Exists(path))
                throw new FileNotFoundException(L.F("MissingMusicMessage", path), path);
            string asset = reference.Document.ImportAsset(path);
            reference.Document.Set(reference.Document.Settings, "songFilename", new JValue(asset));
            _closeMissingMusicPopup = true;
        }
        catch (Exception error) { _missingMusicError = error.Message; }
    }

    private void CancelMissingMusicSearch()
    {
        _missingMusicSearchCancellation?.Cancel();
        _missingMusicSearchCancellation?.Dispose();
        _missingMusicSearchCancellation = null;
        _missingMusicSearch = null;
    }

    private void DismissMissingMusic()
    {
        CancelMissingMusicSearch();
        _missingMusicReference = null;
        _closeMissingMusicPopup = false;
        _openMissingMusicPopup = false;
        _missingMusicPickerOpen = false;
        _missingMusicCandidates = [];
    }
}
