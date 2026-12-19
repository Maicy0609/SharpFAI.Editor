using System.Text;
using ImGui4NET;
using SharpFAI.Editor.Android.Platform;
using SharpFAI.Player;

namespace SharpFAI.Editor.Android.Ui;

internal sealed class ImGuiFileDialog(IFileDialogStorage storage, float density)
{
    private sealed record PendingFile(FileDialogRequest Request, Action<string?> Completed, CancellationToken Cancellation);
    private readonly Queue<PendingFile> _pending = new();
    private readonly byte[] _fileNameBuffer = new byte[512];
    private FileDialogRequest _request = new("文件", []);
    private CancellationToken _cancellation;
    private Action<string?>? _completed;
    private bool _openRequested;
    private bool _finishRequested;
    private string? _resultPath;
    private int _lastDrawFrame = -1;
    private string _rootPath = "";
    private string _currentDirectory = "";
    private string _selectedPath = "";
    private string? _error;
    private bool _confirmOverwrite;
    private bool _allFiles;
    private List<FileEntry> _entries = [];

    public bool IsOpen => _completed is not null || _pending.Count > 0;

    public bool TryOpen(FileDialogRequest request, Action<string?> completed, CancellationToken cancellation = default)
    {
        _pending.Enqueue(new(request, completed, cancellation));
        return true;
    }

    private void Start(PendingFile pending)
    {
        StorageRoot root = storage.DefaultRoot;
        _request = pending.Request;
        _completed = pending.Completed;
        _cancellation = pending.Cancellation;
        _rootPath = _currentDirectory = root.Path;
        if (_request.InitialDirectory is { Length: > 0 } initial && Directory.Exists(initial) &&
            storage.Roots.Any(candidate => IsAtOrInside(initial, candidate.Path)))
            _currentDirectory = Path.GetFullPath(initial);
        _selectedPath = "";
        _error = null;
        _openRequested = true;
        _finishRequested = false;
        _resultPath = null;
        _confirmOverwrite = false;
        _allFiles = false;
        SetFileName(_request.SuggestedName ?? "");
        Refresh();
    }

    public void Cancel()
    {
        if (_completed is not null) Complete(null);
        else if (_pending.TryDequeue(out var pending)) pending.Completed(null);
    }

    public void CancelAll()
    {
        var pending = _pending.ToArray();
        _pending.Clear();
        Finish(null);
        foreach (var item in pending) item.Completed(null);
    }

    public void RestorePopup()
    {
        _openRequested = _completed is not null;
        _lastDrawFrame = -1;
    }

    public unsafe void Draw()
    {
        if (_lastDrawFrame == ImGui.GetFrameCount()) return;
        while (_completed is null && _pending.TryDequeue(out var next))
        {
            if (next.Cancellation.IsCancellationRequested) next.Completed(null);
            else Start(next);
        }
        if (_completed is null) return;
        _lastDrawFrame = ImGui.GetFrameCount();
        if (_cancellation.IsCancellationRequested) Complete(null);
        if (_openRequested && _finishRequested)
        {
            Finish(null);
            return;
        }
        string windowId = _request.Title + "###sharpfai-file-dialog";
        if (_openRequested)
        {
            ImGui.OpenPopup(windowId);
            _openRequested = false;
        }
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(
            V2(viewport->WorkPos.x + viewport->WorkSize.x * .5f, viewport->WorkPos.y + viewport->WorkSize.y * .5f),
            (int)ImGuiCond.ImGuiCond_Always,
            V2(.5f, .5f));
        ImGui.SetNextWindowSize(V2(
            Math.Max(1, viewport->WorkSize.x * .94f),
            Math.Max(1, viewport->WorkSize.y * .92f)),
            (int)ImGuiCond.ImGuiCond_Always);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.ImGuiWindowFlags_NoResize |
            ImGuiWindowFlags.ImGuiWindowFlags_NoMove |
            ImGuiWindowFlags.ImGuiWindowFlags_NoCollapse |
            ImGuiWindowFlags.ImGuiWindowFlags_NoSavedSettings |
            ImGuiWindowFlags.ImGuiWindowFlags_NoDocking;
        bool open = true;
        using var theme = WindowThemeRuntime.Push(windowId, "file-dialog");
        var padding = ImGui.GetStyle()->FramePadding;
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_FramePadding,
            V2(Math.Max(padding.x, 8 * density), Math.Max(padding.y, 7 * density)));
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_WindowRounding, Math.Max(ImGui.GetStyle()->WindowRounding, 8 * density));
        bool visible = ImGui.BeginPopupModal(windowId, ref open, (int)flags) != 0;
        ImGui.PopStyleVar(2);
        if (!visible)
        {
            if (!open || ImGui.IsPopupOpen(windowId) == 0)
                Finish(null);
            return;
        }
        WindowThemeRuntime.DrawBackground();
        if (_finishRequested)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            Finish(_resultPath);
            return;
        }

        // Keep touch targets large without changing the surrounding settings window.
        ImGui.PushStyleVar((int)ImGuiStyleVar.ImGuiStyleVar_FramePadding,
            V2(Math.Max(padding.x, 8 * density), Math.Max(padding.y, 7 * density)));
        string formats = _request.Extensions.Length == 0 ? "所有文件" :
            string.Join(" / ", _request.Extensions.Select(extension => "." + extension.TrimStart('*', '.')));
        ImGui.TextWrapped((_request.Save ? "保存格式：" : "文件格式：") + formats);
        if (_request.IncludeAllFiles && _request.Extensions.Length > 0)
        {
            if (ImGui.Checkbox("显示所有文件", ref _allFiles) != 0) Refresh();
        }
        ImGui.Separator();

        DrawRoots();
        ContinueRow(72 * density);
        if (ImGui.Button("刷新", V2(72 * density, 0)) != 0)
            Refresh();
        if (!storage.HasExternalStoragePermission)
        {
            ContinueRow(148 * density);
            if (ImGui.Button("允许访问存储", V2(148 * density, 0)) != 0)
                storage.RequestExternalStoragePermission();
        }

        DrawPathBar();
        if (_error is { Length: > 0 })
            ImGui.TextWrapped(_error);

        DrawEntries();

        if (_request.Save)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("文件名");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            if (EditText("##file-name", _fileNameBuffer) != 0)
            {
                _error = null;
                _confirmOverwrite = false;
            }
        }

        if (_confirmOverwrite)
        {
            ImGui.TextColored(V4(1f, .72f, .28f, 1f), "文件已经存在，确认覆盖吗？");
            if (ImGui.Button("覆盖", V2(96 * density, 0)) != 0)
                CompleteSave(overwrite: true);
            ImGui.SameLine();
            if (ImGui.Button("返回", V2(96 * density, 0)) != 0)
                _confirmOverwrite = false;
        }
        else
        {
            string action = _request.Save ? "保存" : "打开";
            bool enabled = _request.Save
                ? GetFileName().Length > 0
                : _selectedPath.Length > 0 && File.Exists(_selectedPath);
            if (!enabled)
                ImGui.BeginDisabled();
            if (ImGui.Button(action, V2(112 * density, 0)) != 0)
                Accept();
            if (!enabled)
                ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("取消", V2(112 * density, 0)) != 0)
                Cancel();
        }

        if (!open)
            Cancel();
        if (_finishRequested)
            ImGui.CloseCurrentPopup();
        ImGui.PopStyleVar();
        ImGui.EndPopup();
        if (_finishRequested)
            Finish(_resultPath);
    }

    private void DrawRoots()
    {
        IReadOnlyList<StorageRoot> roots = storage.Roots;
        for (int index = 0; index < roots.Count; index++)
        {
            StorageRoot root = roots[index];
            if (index > 0)
                ContinueRow(84 * density);
            bool current = string.Equals(_rootPath, root.Path, StringComparison.OrdinalIgnoreCase);
            string label = root.Name switch
            {
                "SharpFAI" => "SharpFAI",
                "App" => "App",
                "Device" => "设备",
                "Documents" => "文档",
                _ => root.Name
            };
            if (ImGui.Button(current ? $"[{label}]" : label, V2(84 * density, 0)) != 0)
                Navigate(root, root.Path);
        }
    }

    private void DrawPathBar()
    {
        if (ImGui.Button("上级", V2(72 * density, 0)) != 0)
            NavigateToParent();
        ImGui.SameLine();
        ImGui.TextWrapped(_currentDirectory);
        ImGui.Separator();
    }

    private unsafe void DrawEntries()
    {
        float footer = (ImGui.GetFrameHeight() + ImGui.GetStyle()->ItemSpacing.y) * (_request.Save ? 2 : 1);
        if (_confirmOverwrite) footer += ImGui.GetTextLineHeightWithSpacing();
        if (ImGui.BeginChild("##entries", V2(0, Math.Max(1, ImGui.GetContentRegionAvail().y - footer)), 1) == 0)
        {
            ImGui.EndChild();
            return;
        }

        foreach (FileEntry entry in _entries)
        {
            string label = entry.IsDirectory ? $"[目录] {entry.Name}" : entry.Name;
            bool selected = !entry.IsDirectory &&
                string.Equals(entry.FullPath, _selectedPath, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(label, (byte)(selected ? 1 : 0), 0,
                    V2(0, Math.Max(ImGui.GetTextLineHeight(), 40 * density))) == 0)
                continue;
            if (entry.IsDirectory)
            {
                NavigateTo(entry.FullPath);
                break;
            }

            _selectedPath = entry.FullPath;
            if (_request.Save) SetFileName(entry.Name);
            _error = null;
            _confirmOverwrite = false;
            if (!_request.Save && ImGui.IsMouseDoubleClicked(0) != 0)
                Accept();
        }

        if (_entries.Count == 0)
            ImGui.TextDisabled("此目录中没有匹配的文件或文件夹");
        ImGui.EndChild();
    }

    private void Navigate(StorageRoot root, string path)
    {
        _rootPath = root.Path;
        NavigateTo(path);
    }

    private void NavigateTo(string path)
    {
        try
        {
            _currentDirectory = Path.GetFullPath(path);
            _selectedPath = "";
            _error = null;
            _confirmOverwrite = false;
            Refresh();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _error = error.Message;
        }
    }

    private void NavigateToParent()
    {
        string? parent = Directory.GetParent(_currentDirectory)?.FullName;
        if (parent is null)
        {
            _error = "已经到达可浏览目录的顶端。";
            return;
        }

        StorageRoot? containingRoot = storage.Roots
            .Where(root => IsAtOrInside(parent, root.Path))
            .OrderByDescending(root => Path.GetFullPath(root.Path).Length)
            .Cast<StorageRoot?>()
            .FirstOrDefault();
        if (containingRoot is null)
        {
            _error = "上级目录不在可访问的存储范围内。";
            return;
        }

        _rootPath = containingRoot.Path;
        NavigateTo(parent);
    }

    private static bool IsAtOrInside(string path, string root)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string normalizedPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        if (normalizedPath.Equals(normalizedRoot, comparison))
            return true;
        if (normalizedRoot.Length == 0)
            return normalizedPath.StartsWith(Path.DirectorySeparatorChar);
        return normalizedPath.StartsWith(
            normalizedRoot + Path.DirectorySeparatorChar,
            comparison);
    }

    private void Refresh()
    {
        try
        {
            DirectoryInfo directory = new(_currentDirectory);
            _entries = directory.EnumerateFileSystemInfos()
                .Where(item => item is DirectoryInfo ||
                    item is FileInfo file && _request.MatchesFile(file.FullName, _allFiles))
                .Select(item => new FileEntry(item.Name, item.FullName, item is DirectoryInfo))
                .OrderByDescending(item => item.IsDirectory)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _entries = [];
            _error = error.Message;
        }
    }

    private void Accept()
    {
        if (!_request.Save)
        {
            if (!File.Exists(_selectedPath))
            {
                _error = "请选择一个文件。";
                return;
            }
            Complete(_selectedPath);
            return;
        }

        CompleteSave(overwrite: false);
    }

    private void CompleteSave(bool overwrite)
    {
        string path;
        try { path = _request.GetSavePath(_currentDirectory, GetFileName()); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            _error = error.Message;
            return;
        }
        if (Directory.Exists(path))
        {
            _error = "已经存在同名文件夹，请输入一个新文件名。";
            return;
        }
        if (File.Exists(path) && !overwrite)
        {
            if (_request.AllowOverwrite)
                _confirmOverwrite = true;
            else
                _error = "文件已经存在，请输入一个新文件名。";
            return;
        }
        Complete(path);
    }

    private void Complete(string? path)
    {
        _resultPath = path is null ? null : Path.GetFullPath(path);
        _finishRequested = true;
    }

    private void Finish(string? path)
    {
        // Invoke after the popup has been closed: a successful save may now open another picker.
        Action<string?>? callback = _completed;
        _completed = null;
        _finishRequested = false;
        callback?.Invoke(path);
    }

    private static unsafe void ContinueRow(float width)
    {
        float right = ImGui.GetCursorScreenPos().x + ImGui.GetContentRegionAvail().x;
        if (right - ImGui.GetItemRectMax().x >= width + ImGui.GetStyle()->ItemSpacing.x)
            ImGui.SameLine();
    }

    private string GetFileName()
    {
        int end = Array.IndexOf(_fileNameBuffer, (byte)0);
        if (end < 0) end = _fileNameBuffer.Length;
        return Encoding.UTF8.GetString(_fileNameBuffer, 0, end).Trim();
    }

    private void SetFileName(string value)
    {
        Array.Clear(_fileNameBuffer);
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Array.Copy(bytes, _fileNameBuffer, Math.Min(bytes.Length, _fileNameBuffer.Length - 1));
    }

    private unsafe static int EditText(string id, byte[] buffer)
    {
        fixed (byte* pointer = buffer)
            return ImGui.InputText(id, (sbyte*)pointer, (nuint)buffer.Length);
    }

    private static ImVec2 V2(float x, float y) => new() { x = x, y = y };
    private static ImVec4 V4(float r, float g, float b, float a) => new() { x = r, y = g, z = b, w = a };
    private readonly record struct FileEntry(string Name, string FullPath, bool IsDirectory);
}
