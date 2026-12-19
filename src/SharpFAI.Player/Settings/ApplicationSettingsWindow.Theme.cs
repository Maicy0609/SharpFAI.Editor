using System.Text;
using ImGui4NET;

namespace SharpFAI.Player;

public sealed unsafe partial class ApplicationSettingsWindow
{
    private string _themeSearch = "";
    private string _themeGroup = "All";
    private string _themeSection = "Colors";
    private string _themeWindow = "";
    private string? _backgroundPickerError;

    private WindowTheme SelectedWindow => _draft.WindowThemes.Overrides.GetValueOrDefault(_themeWindow) ?? new();
    private ApplicationThemeSettings EditingTheme => _themeWindow.Length == 0 ? _draft.Theme : SelectedWindow.Appearance;

    private void DrawThemeOptions(bool editor)
    {
        if (Theme is null)
        {
            Note(Tr("当前宿主尚未提供主题调色板。", "The host has not supplied a theme palette."));
            return;
        }

        var windows = WindowThemeRuntime.Current?.KnownWindows;
        string WindowTitle(string id) => id.Length == 0 ? Tr("全局主题", "Application theme") :
            windows?.GetValueOrDefault(id) ?? id;
        string[] targets = ["", .. (windows?.Keys ?? []).Concat(_draft.WindowThemes.Overrides.Keys)
            .Distinct(StringComparer.Ordinal).OrderBy(WindowTitle, StringComparer.CurrentCulture)];
        if (Choice("theme-window", Tr("应用范围", "Apply to"), targets, _themeWindow, WindowTitle, out string window))
        {
            _themeWindow = window;
            _backgroundPickerError = null;
        }
        if (_themeWindow.Length != 0 && !targets.Contains(_themeWindow)) _themeWindow = "";
        bool perWindow = _themeWindow.Length != 0;
        if (Choice("theme-preset", Tr("基础主题", "Base theme"), ApplicationThemeColors.Presets,
                EditingTheme.Preset, value => perWindow && value == "Default"
                    ? Tr("继承全局", "Inherit application theme") : PresetTitle(value), out string preset))
            SetEditingTheme(EditingTheme with { Preset = preset });
        if (perWindow)
        {
            DrawBackgroundOptions();
            ImGui.BeginDisabled((byte)(_draft.WindowThemes.Overrides.ContainsKey(_themeWindow) ? 0 : 1));
            if (ImGui.Button(Tr("恢复窗口默认", "Reset window appearance") + "###window-theme-reset", default) != 0)
            {
                SetWindowTheme(_themeWindow, null);
                _backgroundPickerError = null;
            }
            ImGui.EndDisabled();
        }
        Note(Tr("改动实时预览，点击应用保存。", "Changes are previewed live. Select Apply to save."));
        if (Choice("theme-section", Tr("编辑项目", "Customize"), ["Colors", "Metrics"], _themeSection,
                value => value == "Colors" ? Tr("颜色", "Colors") : Tr("圆角、尺寸与粗细", "Rounding, sizes and thickness"),
                out string section)) _themeSection = section;
        if (_themeSection == "Metrics") DrawThemeMetricOptions(editor);
        else DrawThemeColorOptions(editor);
    }

    private void SetWindowTheme(string id, WindowTheme? theme) =>
        Change(_draft with { WindowThemes = _draft.WindowThemes.With(id, theme) });

    private void SetEditingTheme(ApplicationThemeSettings theme)
    {
        if (_themeWindow.Length == 0) Change(_draft with { Theme = theme });
        else SetWindowTheme(_themeWindow, SelectedWindow with { Appearance = theme });
    }

    private void DrawBackgroundOptions()
    {
        var selected = SelectedWindow;
        Section(Tr("窗口背景图片", "Window background image"));
        if (ImGui.Button(Tr("选择图片…", "Choose image…") + "###window-background-browse", default) != 0)
        {
            string id = _themeWindow;
            _backgroundPickerError = null;
            try
            {
                if (!ApplicationFileDialogs.Show(new(Tr("选择窗口背景图片", "Choose window background image"),
                        ["png", "jpg", "jpeg", "webp", "bmp", "gif"],
                        InitialDirectory: Path.GetDirectoryName(selected.BackgroundImage)), chosenPath =>
                    {
                        if (!IsOpen || string.IsNullOrWhiteSpace(chosenPath)) return;
                        var current = _draft.WindowThemes.Overrides.GetValueOrDefault(id) ?? new();
                        SetWindowTheme(id, current with { BackgroundImage = chosenPath });
                    }))
                    _backgroundPickerError = Tr("无法打开文件选择器。", "The file picker could not be opened.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                _backgroundPickerError = error.Message;
            }
        }
        if (selected.BackgroundImage is { } path)
        {
            ImGui.SameLine();
            if (ImGui.Button(Tr("移除图片", "Remove image") + "###window-background-remove", default) != 0)
                SetWindowTheme(_themeWindow, selected with { BackgroundImage = null });
            else
            {
                Note(Path.GetFileName(path));
                if (WindowThemeRuntime.Current?.GetBackground(path).Error is { } error)
                    Note(Tr("无法加载图片。", "Could not load the image.") + " " + error);
                if (Choice("window-background-fit", Tr("图片缩放", "Image fitting"), BackgroundFits,
                        selected.BackgroundFit, BackgroundFitTitle, out var fit))
                    SetWindowTheme(_themeWindow, SelectedWindow with { BackgroundFit = fit });
                if (Percent("window-background-opacity", Tr("图片不透明度", "Image opacity"), selected.BackgroundOpacity,
                        100, out int opacity))
                    SetWindowTheme(_themeWindow, SelectedWindow with { BackgroundOpacity = opacity });
            }
        }
        if (_backgroundPickerError is { } pickerError) Note(pickerError);
    }

    private static readonly WindowBackgroundFit[] BackgroundFits = Enum.GetValues<WindowBackgroundFit>();

    private string BackgroundFitTitle(WindowBackgroundFit fit) => fit switch
    {
        WindowBackgroundFit.Contain => Tr("完整显示", "Contain"),
        WindowBackgroundFit.Stretch => Tr("拉伸", "Stretch"),
        _ => Tr("裁剪铺满", "Cover"),
    };

    private void DrawThemeColorOptions(bool editor)
    {
        ImGui.BeginDisabled((byte)(EditingTheme.Colors.Count == 0 ? 1 : 0));
        if (ImGui.Button(Tr("重置本主题颜色", "Reset theme colors") + "###theme-reset-colors", default) != 0)
            SetEditingTheme(EditingTheme with { Colors = new(StringComparer.Ordinal) });
        ImGui.EndDisabled();
        Note(Tr("支持 RGBA / HEX；重置后继承基础主题。", "RGBA / HEX colors. Reset to inherit the base theme."));

        Row(Tr("搜索颜色", "Find a color"));
        byte* search = stackalloc byte[256];
        var buffer = new Span<byte>(search, 256);
        buffer.Clear();
        Encoding.UTF8.GetBytes(_themeSearch.AsSpan(), buffer[..255]);
        if (ImGui.InputTextWithHint("##theme-search", Tr("名称或配置键", "Name or config key"),
                (sbyte*)search, 256, 0) != 0)
            _themeSearch = Encoding.UTF8.GetString(buffer[..buffer.IndexOf((byte)0)]);

        string[] groups = ["All", .. ApplicationThemeColors.Groups.Where(group => editor || group != "Editor")];
        if (Choice("theme-group", Tr("颜色分类", "Color group"), groups, _themeGroup,
                value => value == "All" ? Tr("全部", "All") : ApplicationThemeColors.GroupTitle(value, _chinese),
                out string groupChoice))
            _themeGroup = groupChoice;

        bool found = false;
        foreach (string group in ApplicationThemeColors.Groups)
        {
            if (_themeGroup != "All" && _themeGroup != group) continue;
            var roles = ApplicationThemeColors.All.Where(role => role.Group == group && (editor || !role.EditorOnly) &&
                (string.IsNullOrWhiteSpace(_themeSearch) || role.Id.Contains(_themeSearch, StringComparison.OrdinalIgnoreCase) ||
                 role.Chinese.Contains(_themeSearch, StringComparison.OrdinalIgnoreCase) ||
                 role.English.Contains(_themeSearch, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (roles.Length == 0) continue;
            found = true;
            if (ImGui.CollapsingHeader(ApplicationThemeColors.GroupTitle(group, _chinese) + $" ({roles.Length})###theme-group-{group}",
                    (int)ImGuiTreeNodeFlags.ImGuiTreeNodeFlags_DefaultOpen) == 0) continue;
            foreach (var role in roles) DrawThemeColor(role);
        }
        if (!found) Note(Tr("没有匹配的颜色。", "No matching colors."));
    }

    private void DrawThemeMetricOptions(bool editor)
    {
        ImGui.BeginDisabled((byte)(EditingTheme.Metrics.Count == 0 ? 1 : 0));
        if (ImGui.Button(Tr("重置 UI 尺寸", "Reset UI sizes") + "###theme-reset-metrics", default) != 0)
            SetEditingTheme(EditingTheme with { Metrics = new(StringComparer.Ordinal) });
        ImGui.EndDisabled();
        Note(Tr("逻辑像素；默认面板尺寸在恢复默认布局时生效。",
            "Logical pixels. Default panel sizes apply when resetting layout."));
        foreach (string group in new[] { "Rounding", "Thickness", "Spacing", "Sizes", "Workspace" })
        {
            var roles = ApplicationThemeMetrics.All.Where(role => role.Group == group && (editor || !role.EditorOnly) &&
                (_themeWindow.Length == 0 || role.Native)).ToArray();
            if (roles.Length == 0 || ImGui.CollapsingHeader(ApplicationThemeMetrics.GroupTitle(group, _chinese) +
                    $"###theme-metrics-{group}", (int)ImGuiTreeNodeFlags.ImGuiTreeNodeFlags_DefaultOpen) == 0) continue;
            foreach (var role in roles)
            {
                ImGui.PushID(role.Id);
                Row(_chinese ? role.Chinese : role.English);
                float available = ImGui.GetContentRegionAvail().x;
                string reset = Tr("重置", "Reset");
                float resetWidth = ImGui.CalcTextSize(reset).x + 2 * ImGui.GetStyle()->FramePadding.x;
                bool inline = available >= resetWidth + 80 * _layoutScale;
                ImGui.SetNextItemWidth(Math.Max(1, Math.Min(270 * _layoutScale,
                    available - (inline ? resetWidth + ImGui.GetStyle()->ItemSpacing.x : 0))));
                float value = EditingTheme.Metrics.TryGetValue(role.Id, out float chosen) ? chosen : Theme!.GlobalMetric(role.Id);
                if (ImGui.DragFloat("##metric", ref value, role.Maximum > 100 ? 1 : .1f,
                        role.Minimum, role.Maximum, "%.1f px", (int)ImGuiSliderFlags.ImGuiSliderFlags_AlwaysClamp) != 0)
                    SetEditingTheme(EditingTheme.WithMetric(role.Id, value));
                if (ImGui.IsItemHovered() != 0) ImGui.SetTooltip(role.Id);
                if (inline) ImGui.SameLine();
                ImGui.BeginDisabled((byte)(EditingTheme.Metrics.ContainsKey(role.Id) ? 0 : 1));
                if (ImGui.Button(reset + "##reset-metric", default) != 0)
                    SetEditingTheme(EditingTheme.WithMetric(role.Id, null));
                ImGui.EndDisabled();
                ImGui.PopID();
            }
        }
    }

    private void DrawThemeColor(ThemeColorDefinition role)
    {
        ImGui.PushID(role.Id);
        Row(_chinese ? role.Chinese : role.English);
        float available = ImGui.GetContentRegionAvail().x;
        string reset = Tr("重置", "Reset");
        float resetWidth = ImGui.CalcTextSize(reset).x + 2 * ImGui.GetStyle()->FramePadding.x;
        bool inline = available >= resetWidth + 110 * _layoutScale;
        ImGui.SetNextItemWidth(Math.Max(1, Math.Min(270 * _layoutScale,
            available - (inline ? resetWidth + ImGui.GetStyle()->ItemSpacing.x : 0))));
        var value = _themeWindow.Length != 0 && WindowThemeRuntime.Current is { } windows
            ? windows.Color(Theme!, EditingTheme, role)
            : role.Style is { } style ? Theme!.Color(style) : Theme!.GlobalCustom(role.Id);
        float* color = stackalloc float[4] { value.x, value.y, value.z, value.w };
        const ImGuiColorEditFlags flags = ImGuiColorEditFlags.ImGuiColorEditFlags_DisplayHex |
            ImGuiColorEditFlags.ImGuiColorEditFlags_AlphaBar | ImGuiColorEditFlags.ImGuiColorEditFlags_AlphaPreviewHalf;
        if (ImGui.ColorEdit4("##color", color, (int)flags) != 0)
            SetEditingTheme(EditingTheme.WithColor(role.Id,
                ApplicationThemeColors.Format(new() { x = color[0], y = color[1], z = color[2], w = color[3] })));
        if (ImGui.IsItemHovered() != 0) ImGui.SetTooltip(role.Id);
        _choiceOpen |= ImGui.IsPopupOpen((string?)null, (int)ImGuiPopupFlags.ImGuiPopupFlags_AnyPopupId) != 0;
        if (inline) ImGui.SameLine();
        ImGui.BeginDisabled((byte)(EditingTheme.Colors.ContainsKey(role.Id) ? 0 : 1));
        if (ImGui.Button(reset + "##reset-color", default) != 0)
            SetEditingTheme(EditingTheme.WithColor(role.Id, null));
        ImGui.EndDisabled();
        ImGui.PopID();
    }

    private string PresetTitle(string preset) => preset switch
    {
        "Dark" => Tr("深色", "Dark"), "Light" => Tr("浅色", "Light"),
        "HighContrast" => Tr("高对比", "High contrast"), _ => Tr("默认", "Default"),
    };
}
