using System.Diagnostics;
using ImGui4NET;
using SharpFAI.Player;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Storage;
using SharpFAI.Editor.Widgets;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _externalOpenRequests = new();
    private LevelArchive? _archiveChoices;
    private bool _openArchivePicker;

    internal void QueueOpenLevel(string path) => _externalOpenRequests.Enqueue(path);

    private void ProcessExternalOpenRequests()
    {
        if (ShortcutOverlayOpen || _archiveChoices is not null ||
            _videoExport?.Request is not null || _modFrameJob is not null || !_externalOpenRequests.TryDequeue(out string? path))
            return;
        SetCanvasOnly(false);
        FinishNumericEdit();
        Confirm(() =>
        {
            try { OpenLevelPath(path); }
            catch (Exception error) { ShowError(error); }
        });
    }

    private void OpenLevelPath(string path)
    {
        long started = Stopwatch.GetTimestamp();
        if (!LevelArchive.IsZip(path))
        {
            SetDocument(new(path), started);
            return;
        }

        LevelArchive archive = LevelArchive.Extract(path);
        if (archive.Levels.Count == 1)
            SetDocument(new(Path.Combine(archive.DirectoryPath, archive.Levels[0])), started);
        else
            ChooseArchiveLevel(archive);
    }

    internal void ChooseArchiveLevel(LevelArchive archive)
    {
        _archiveChoices = archive;
        _openArchivePicker = true;
    }

    private void DrawArchivePicker()
    {
        if (_archiveChoices is not { } archive)
            return;

        string title = L.T("ChooseArchiveLevel") + "###archive-level-picker";
        if (_openArchivePicker)
        {
            ImGui.OpenPopup(title);
            _openArchivePicker = false;
        }
        using var theme = WindowThemeRuntime.Push(title);
        if (ImGui.BeginPopupModal(title) == 0)
            return;

        WindowThemeRuntime.DrawBackground();
        string? selection = null;
        float height = Math.Clamp(archive.Levels.Count, 3, 10) * ImGui.GetFrameHeightWithSpacing();
        if (ImGui.BeginChild("##archive-levels", WidgetDraw.V2(600, height), 0,
            (int)ImGuiWindowFlags.ImGuiWindowFlags_HorizontalScrollbar) != 0)
        {
            for (int i = 0; i < archive.Levels.Count; i++)
            {
                // Paths may contain ImGui label markers, so render them as text beside the action.
                if (ImGui.Button($"{i + 1}##archive-level", WidgetDraw.V2(60, 0)) != 0)
                    selection = archive.Levels[i];
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(archive.Levels[i]);
            }
        }
        ImGui.EndChild();

        if (ImGui.Button(L.T("Cancel"), default) != 0 || Pressed(ImGuiKey.ImGuiKey_Escape) || selection is not null)
        {
            _archiveChoices = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();

        if (selection is not null)
        {
            try { SetDocument(new(Path.Combine(archive.DirectoryPath, selection))); }
            catch (Exception error) { ShowError(error); }
        }
    }
}
