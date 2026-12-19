using ImGui4NET;
#if !ANDROID
using NativeFileDialog;
#endif
using SharpFAI.Editor.Mods;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Storage;
using SharpFAI.ModApi;
using SharpFAI.Player.ModSupport;
using SharpFAI.Player;

namespace SharpFAI.Editor;

internal sealed unsafe partial class EditorWindow
{
    private Task<CompatibleChart>? _compatibilityTask;
    private CancellationTokenSource? _compatibilityCancellation;
    private CompatibleChart? _compatibleChart;
    private bool _openCompatibleExport;
    private bool _closeCompatibleExport;
    private string? _compatibilitySource;
    private const string CompatiblePopup = "###compatible-chart";

    private void PrepareCompatibleExport()
    {
        if (_compatibilityTask is not null) return;
        FinishNumericEdit();
        SharpFAI.Serialization.Level snapshot;
        try
        {
            snapshot = _document.SnapshotForOutput(GetBranchDraft(_document));
        }
        catch (Exception error)
        {
            ShowError(error);
            return;
        }
        _compatibilitySource = _document.PlaybackPath;
        var converters = _modUi?.Host.Entries<CompatibilityConverter>(UiHost.Editor).ToArray() ?? [];
        _compatibilityCancellation = new();
        var token = _compatibilityCancellation.Token;
        _compatibilityTask = Task.Run(() => CompatibleChartExport.CreateAsync(snapshot, converters, token), token);
        _openCompatibleExport = true;
    }

    private void CancelCompatibleExport()
    {
        var cancellation = _compatibilityCancellation;
        var task = _compatibilityTask;
        _compatibilityTask = null;
        _compatibilityCancellation = null;
        _compatibleChart = null;
        _closeCompatibleExport = false;
        if (cancellation is null) return;
        cancellation.Cancel();
        if (task is null) cancellation.Dispose();
        else _ = task.ContinueWith(completed =>
        {
            _ = completed.Exception;
            cancellation.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void DrawCompatibleExport()
    {
        if (_compatibilityTask is { IsCompleted: true } task)
        {
            _compatibilityTask = null;
            if (task.IsCompletedSuccessfully) _compatibleChart = task.Result;
            else if (task.Exception is { } error) ShowError(error.GetBaseException());
            _compatibilityCancellation?.Dispose();
            _compatibilityCancellation = null;
        }
        string title = (L.IsChinese ? "导出原版兼容副本" : "Export vanilla-compatible copy") + CompatiblePopup;
        if (_openCompatibleExport)
        {
            _openCompatibleExport = false;
            ImGui.OpenPopup(title);
        }
        using var theme = WindowThemeRuntime.Push(title);
        if (ImGui.BeginPopupModal(title, 0) == 0) return;
        WindowThemeRuntime.DrawBackground();
        if (_closeCompatibleExport)
        {
            _closeCompatibleExport = false;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        if (_compatibilityTask is not null)
            ImGui.TextUnformatted(L.IsChinese ? "正在转换 Mod 事件…" : "Converting Mod events…");
        else if (_compatibleChart is { } result)
        {
            ImGui.TextUnformatted(L.IsChinese ? $"已转换 {result.Converted} 个 Mod 事件" : $"Converted {result.Converted} Mod events");
            if (result.Notices.Count > 0)
            {
                ImGui.TextUnformatted(L.IsChinese ? "省略或近似转换的项目" : "Omitted or approximate items");
                if (ImGui.BeginChild("##compatible-chart-notices", new ImVec2 { x = 480, y = 160 }) != 0)
                    foreach (string notice in result.Notices) ImGui.TextUnformatted(notice);
                ImGui.EndChild();
            }
            if (ImGui.Button(L.T("Save"), default) != 0 && WriteCompatibleChart(result))
            {
                _compatibleChart = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
        }
        if (ImGui.Button(L.T("Cancel"), default) != 0)
        {
            CancelCompatibleExport();
            ImGui.CloseCurrentPopup();
        }
        ApplicationFileDialogs.DrawOverlay?.Invoke();
        ImGui.EndPopup();
    }

    private bool WriteCompatibleChart(CompatibleChart result)
    {
        try
        {
            string source = Path.GetFullPath(_compatibilitySource!);
#if ANDROID
            if (!ApplicationFileDialogs.Show(new(L.IsChinese ? "保存原版兼容副本" : "Save vanilla-compatible copy",
                    ["adofai"], Save: true, InitialDirectory: Path.GetDirectoryName(source),
                    SuggestedName: Path.GetFileNameWithoutExtension(source) + "-vanilla.adofai"), file =>
                {
                    if (string.IsNullOrWhiteSpace(file)) return;
                    if (WriteCompatibleChartFile(result, source, file))
                    {
                        _compatibleChart = null;
                        _closeCompatibleExport = true;
                    }
                }))
                throw new InvalidOperationException("Android file dialog is unavailable.");
            return false;
#else
            string? file = NativeFileDialog.NativeFileDialog.GetFileDialog()?.SaveFile(L.IsChinese ? "保存原版兼容副本" : "Save vanilla-compatible copy",
                Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + "-vanilla.adofai",
                new SaveFileFilter { Filter = new() { ["ADOFAI"] = "adofai" } });
            if (string.IsNullOrWhiteSpace(file)) return false;
            return WriteCompatibleChartFile(result, source, file);
#endif
        }
        catch (Exception error) { ShowError(error); return false; }
    }

    private bool WriteCompatibleChartFile(CompatibleChart result, string source, string file)
    {
        try
        {
            if (!Path.HasExtension(file)) file += ".adofai";
            string destination = Path.GetFullPath(file);
            if (string.Equals(source, destination, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new IOException(L.IsChinese ? "请为兼容副本选择另一个文件。" : "Choose a separate file for the compatible copy.");
            EditorFileStorage.SaveChartWithAssets(destination, result.Level, Path.GetDirectoryName(source)!);
            return true;
        }
        catch (Exception error) { ShowError(error); return false; }
    }
}
