using System.Globalization;
using ImGui4NET;

namespace SharpFAI.Player;

public sealed record ApplicationThemeSettings
{
    public string Preset { get; init; } = "Default";
    public Dictionary<string, string> Colors { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, float> Metrics { get; init; } = new(StringComparer.Ordinal);

    public ApplicationThemeSettings Normalize()
    {
        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        var metrics = new Dictionary<string, float>(StringComparer.Ordinal);
        if (Colors is not null)
            foreach (var (key, value) in Colors)
                if (ApplicationThemeColors.Find(key) is not null && ApplicationThemeColors.TryParse(value, out var color))
                    colors[key] = ApplicationThemeColors.Format(color);
        if (Metrics is not null)
            foreach (var (key, value) in Metrics)
                if (ApplicationThemeMetrics.Find(key) is { } role && float.IsFinite(value))
                    metrics[key] = Math.Clamp(value, role.Minimum, role.Maximum);
        return new()
        {
            Preset = ApplicationThemeColors.Presets.FirstOrDefault(value =>
                string.Equals(value, Preset, StringComparison.OrdinalIgnoreCase)) ?? "Default",
            Colors = colors,
            Metrics = metrics,
        };
    }

    public ApplicationThemeSettings WithColor(string key, string? value)
    {
        var colors = new Dictionary<string, string>(Colors, StringComparer.Ordinal);
        if (value is null) colors.Remove(key);
        else colors[key] = value;
        return this with { Colors = colors };
    }

    public ApplicationThemeSettings WithMetric(string key, float? value)
    {
        var metrics = new Dictionary<string, float>(Metrics, StringComparer.Ordinal);
        if (value is null) metrics.Remove(key);
        else metrics[key] = value.Value;
        return this with { Metrics = metrics };
    }

    public bool Equals(ApplicationThemeSettings? other) => other is not null && Preset == other.Preset &&
        (ReferenceEquals(Colors, other.Colors) || Colors is not null && other.Colors is not null &&
            Colors.Count == other.Colors.Count && Colors.All(pair =>
                other.Colors.TryGetValue(pair.Key, out string? value) && value == pair.Value)) &&
        (ReferenceEquals(Metrics, other.Metrics) || Metrics is not null && other.Metrics is not null &&
            Metrics.Count == other.Metrics.Count && Metrics.All(pair =>
                other.Metrics.TryGetValue(pair.Key, out float value) && value == pair.Value));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Preset, StringComparer.Ordinal);
        if (Colors is not null)
            foreach (var pair in Colors.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                hash.Add(pair.Key, StringComparer.Ordinal);
                hash.Add(pair.Value, StringComparer.Ordinal);
            }
        if (Metrics is not null)
            foreach (var pair in Metrics.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                hash.Add(pair.Key, StringComparer.Ordinal);
                hash.Add(pair.Value);
            }
        return hash.ToHashCode();
    }
}

public sealed record ThemeColorDefinition(string Id, string Chinese, string English, string Group,
    ImGuiCol? Style = null, string? Default = null, bool EditorOnly = false);

public static class ApplicationThemeColors
{
    public static readonly string[] Presets = ["Default", "Dark", "Light", "HighContrast"];
    public static readonly string[] Groups = ["Text", "Surfaces", "Controls", "Tabs", "Lines", "Plots", "Editor"];
    public static readonly ThemeColorDefinition[] All = Build();
    private static readonly Dictionary<string, ThemeColorDefinition> ById = All.ToDictionary(role => role.Id, StringComparer.Ordinal);

    public static ThemeColorDefinition? Find(string id) => ById.GetValueOrDefault(id);
    public static string Id(ImGuiCol role) => role.ToString()["ImGuiCol_".Length..];

    public static bool TryParse(string? text, out ImVec4 color)
    {
        var hex = text.AsSpan().Trim();
        if (!hex.IsEmpty && hex[0] == '#') hex = hex[1..];
        color = default;
        if (hex.Length is not (6 or 8) || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out uint rgba)) return false;
        if (hex.Length == 6) rgba = rgba << 8 | 255;
        color = new() { x = (rgba >> 24) / 255f, y = (rgba >> 16 & 255) / 255f,
            z = (rgba >> 8 & 255) / 255f, w = (rgba & 255) / 255f };
        return true;
    }

    public static string Format(ImVec4 color)
    {
        static byte Channel(float value) => (byte)MathF.Round(float.IsFinite(value) ? Math.Clamp(value, 0, 1) * 255 : 0);
        return $"#{Channel(color.x):X2}{Channel(color.y):X2}{Channel(color.z):X2}{Channel(color.w):X2}";
    }

    public static ImVec4 Custom(ApplicationThemeSettings theme, string id)
    {
        if (theme.Colors.TryGetValue(id, out string? saved) && TryParse(saved, out var chosen)) return chosen;
        string? value = theme.Preset switch
        {
            "Light" => id switch
            {
                "GlassTint" => "#F0F3F8FF", "WorkspaceBackground" => "#DFE5EEFF",
                "GlassBorder" => "#34445B40", "GlassBorderHovered" => "#1A4D9980",
                "GlassHighlight" => "#FFFFFFFF", "CanvasBackground" => "#E8ECF2FF",
                "CameraCurveX" => "#A63831FF", "CameraCurveY" => "#286934FF",
                "CameraCurveRotation" => "#80550EFF", "CameraCurveZoom" => "#255D91FF",
                "Warning" => "#9C5700FF", "AccentText" => "#FFFFFFFF", _ => null,
            },
            "HighContrast" => id switch
            {
                "GlassTint" or "WorkspaceBackground" or "CanvasBackground" => "#000000FF",
                "GlassBorder" or "GlassBorderHovered" or "GlassHighlight" => "#FFFFFFFF",
                "TimelinePlayhead" => "#FF5050FF", "AccentText" => "#000000FF", _ => null,
            },
            _ => null,
        };
        TryParse(value ?? Find(id)?.Default, out var color);
        return color;
    }

    public static string GroupTitle(string group, bool chinese) => !chinese ? group : group switch
    {
        "Text" => "文字与选区", "Surfaces" => "窗口与背景", "Controls" => "按钮与输入控件",
        "Tabs" => "标签与停靠", "Lines" => "边框与分隔线", "Plots" => "曲线与表格", "Editor" => "玻璃界面与时间轴", _ => group,
    };

    private static ThemeColorDefinition[] Build()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Text"] = "文字", ["TextDisabled"] = "弱化文字", ["TextSelectedBg"] = "文字选区背景",
            ["InputTextCursor"] = "输入光标", ["WindowBg"] = "窗口底色", ["ChildBg"] = "子面板底色",
            ["PopupBg"] = "弹窗底色", ["Border"] = "边框", ["BorderShadow"] = "边框阴影",
            ["FrameBg"] = "输入框底色", ["FrameBgHovered"] = "输入框悬停", ["FrameBgActive"] = "输入框激活",
            ["TitleBg"] = "标题栏", ["TitleBgActive"] = "活动标题栏", ["TitleBgCollapsed"] = "折叠标题栏",
            ["MenuBarBg"] = "菜单栏底色", ["ScrollbarBg"] = "滚动条底色", ["ScrollbarGrab"] = "滚动条滑块",
            ["ScrollbarGrabHovered"] = "滚动条悬停", ["ScrollbarGrabActive"] = "滚动条激活",
            ["CheckMark"] = "强调色／勾选标记", ["CheckboxSelectedBg"] = "复选框选中底色",
            ["SliderGrab"] = "滑块", ["SliderGrabActive"] = "滑块激活", ["Button"] = "按钮底色",
            ["ButtonHovered"] = "按钮悬停", ["ButtonActive"] = "按钮按下", ["Header"] = "列表选中底色",
            ["HeaderHovered"] = "列表悬停", ["HeaderActive"] = "列表激活", ["Separator"] = "分隔线",
            ["SeparatorHovered"] = "分隔线悬停", ["SeparatorActive"] = "分隔线拖动",
            ["ResizeGrip"] = "缩放手柄", ["ResizeGripHovered"] = "缩放手柄悬停", ["ResizeGripActive"] = "缩放手柄拖动",
            ["Tab"] = "标签底色", ["TabHovered"] = "标签悬停", ["TabSelected"] = "选中标签",
            ["TabSelectedOverline"] = "选中标签强调线", ["TabDimmed"] = "非活动窗口标签",
            ["TabDimmedSelected"] = "非活动窗口选中标签", ["TabDimmedSelectedOverline"] = "非活动标签强调线",
            ["DockingPreview"] = "停靠预览", ["DockingEmptyBg"] = "空停靠区",
            ["PlotLines"] = "波形／曲线", ["PlotLinesHovered"] = "曲线悬停", ["PlotHistogram"] = "柱状图",
            ["PlotHistogramHovered"] = "柱状图悬停", ["TableHeaderBg"] = "表头底色",
            ["TableBorderStrong"] = "表格主边线", ["TableBorderLight"] = "表格次边线",
            ["TableRowBg"] = "表格行底色", ["TableRowBgAlt"] = "表格交替行底色",
            ["DragDropTarget"] = "拖放目标", ["NavCursor"] = "键盘焦点框", ["NavHighlight"] = "导航高亮",
            ["NavWindowingHighlight"] = "窗口切换高亮", ["NavWindowingDimBg"] = "窗口切换遮罩",
            ["ModalWindowDimBg"] = "模态弹窗遮罩", ["TextLink"] = "链接文字", ["TextLinkHovered"] = "链接悬停",
        };
        var roles = Enum.GetValues<ImGuiCol>().Distinct().Where(role => (int)role >= 0 && (int)role < (int)ImGuiCol.ImGuiCol_COUNT)
            .Select(role =>
            {
                string id = Id(role);
                string group = id.StartsWith("Text") || id == "InputTextCursor" ? "Text" :
                    id.StartsWith("Tab") && !id.StartsWith("Table") || id.StartsWith("Docking") ? "Tabs" :
                    id.StartsWith("Table") || id.StartsWith("Plot") ? "Plots" :
                    id.StartsWith("Border") || id.StartsWith("Separator") || id.StartsWith("ResizeGrip") ? "Lines" :
                    id.StartsWith("Title") || id.EndsWith("Bg") && id is not "FrameBg" || id.StartsWith("NavWindowing") ? "Surfaces" : "Controls";
                return new ThemeColorDefinition(id, names.GetValueOrDefault(id, id), id, group, role);
            }).ToList();
        roles.AddRange([
            new("Warning", "提示／警告文字", "Warning text", "Text", Default: "#FFBF6BFF"),
            new("AccentText", "强调按钮文字", "Accent button text", "Text", Default: "#0D1A2EFF"),
            new("GlassTint", "玻璃面板底色", "Glass tint", "Editor", Default: "#0F1522FF", EditorOnly: true),
            new("WorkspaceBackground", "窗口模式工作区底色", "Workspace background", "Editor", Default: "#0F1522FF", EditorOnly: true),
            new("GlassBorder", "玻璃边框", "Glass border", "Editor", Default: "#96BEFF1C", EditorOnly: true),
            new("GlassBorderHovered", "玻璃边框悬停", "Hovered glass border", "Editor", Default: "#96BEFF35", EditorOnly: true),
            new("GlassHighlight", "玻璃顶部高光", "Glass highlight", "Editor", Default: "#FFFFFF2D", EditorOnly: true),
            new("GlassShadow", "玻璃阴影", "Glass shadow", "Editor", Default: "#000000FF", EditorOnly: true),
            new("CanvasBackground", "仅轨道／加载时画布底色", "Track-only / loading canvas", "Editor", Default: "#0F1115FF", EditorOnly: true),
            new("TimelinePlayhead", "时间轴播放线", "Timeline playhead", "Editor", Default: "#FF6B6BFF", EditorOnly: true),
            new("TimelineRange", "时间轴播放范围", "Timeline playback range", "Editor", Default: "#F4B551FF", EditorOnly: true),
            new("TimelineTimingEvents", "时间事件", "Timing events", "Editor", Default: "#F1BA62FF", EditorOnly: true),
            new("TimelineCameraEvents", "摄像机事件", "Camera events", "Editor", Default: "#70B1F0FF", EditorOnly: true),
            new("CameraCurveX", "摄像机位置 X", "Camera position X", "Editor", Default: "#E0837AFF", EditorOnly: true),
            new("CameraCurveY", "摄像机位置 Y", "Camera position Y", "Editor", Default: "#8CCB8AFF", EditorOnly: true),
            new("CameraCurveRotation", "摄像机旋转曲线", "Camera rotation curve", "Editor", Default: "#E5C07BFF", EditorOnly: true),
            new("CameraCurveZoom", "摄像机缩放曲线", "Camera zoom curve", "Editor", Default: "#78B7E8FF", EditorOnly: true),
            new("TimelineDecorations", "装饰事件", "Decoration events", "Editor", Default: "#6BCEA1FF", EditorOnly: true),
            new("TimelineEffects", "其他特效事件", "Effect events", "Editor", Default: "#BE9AE4FF", EditorOnly: true),
        ]);
        return roles.ToArray();
    }
}

/// <summary>Resolves a theme against a host's original palette without accumulating frame-local overrides.</summary>
public sealed unsafe class ApplicationThemeRuntime
{
    private ImVec4[] _defaults = [];
    private ImVec4[] _resolved = [];
    private readonly Dictionary<string, ImVec4> _custom = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _defaultMetrics = new(StringComparer.Ordinal);
    private float _scale = 1;
    private ApplicationThemeSettings? _source;
    public ApplicationThemeSettings Settings { get; private set; } = new();

    public void CaptureDefaults()
    {
        _defaults = new ReadOnlySpan<ImVec4>(&ImGui.GetStyle()->Colors, (int)ImGuiCol.ImGuiCol_COUNT).ToArray();
        foreach (var role in ApplicationThemeMetrics.All)
            if (role.Native) _defaultMetrics[role.Id] = ApplicationThemeMetrics.Read(ImGui.GetStyle(), role.Id);
        _source = null;
    }

    public void Apply(ApplicationThemeSettings settings, float scale = 1)
    {
        _scale = scale;
        if (_defaults.Length == 0) CaptureDefaults();
        if (!ReferenceEquals(_source, settings))
        {
            _source = settings;
            Settings = settings.Normalize();
            _defaults.CopyTo(new Span<ImVec4>(&ImGui.GetStyle()->Colors, _defaults.Length));
            var colors = new Span<ImVec4>(&ImGui.GetStyle()->Colors, _defaults.Length);
            ApplyPreset(ImGui.GetStyle(), Settings.Preset);
            foreach (var (id, value) in Settings.Colors)
                if (ApplicationThemeColors.Find(id)?.Style is { } role) colors[(int)role] = Parse(value);
            _resolved = colors.ToArray();
            _custom.Clear();
            foreach (var role in ApplicationThemeColors.All)
                if (role.Style is null) _custom[role.Id] = ApplicationThemeColors.Custom(Settings, role.Id);
        }
        _resolved.CopyTo(new Span<ImVec4>(&ImGui.GetStyle()->Colors, _resolved.Length));
        foreach (var (id, value) in _defaultMetrics)
            ApplicationThemeMetrics.Write(ImGui.GetStyle(), id,
                Settings.Metrics.TryGetValue(id, out float chosen) ? chosen * scale : value);
    }

    public ImVec4 Color(ImGuiCol role) => _resolved[(int)role];
    public ImVec4 Custom(string id) => WindowThemeRuntime.ActiveAppearance is { } appearance &&
        (appearance.Preset != "Default" || appearance.Colors.ContainsKey(id)) ? ApplicationThemeColors.Custom(appearance, id) : GlobalCustom(id);
    internal ImVec4 GlobalCustom(string id) => _custom.TryGetValue(id, out var color) ? color : ApplicationThemeColors.Custom(Settings, id);
    internal float GlobalMetric(string id) => Settings.Metrics.TryGetValue(id, out float chosen) ? chosen :
        _defaultMetrics.TryGetValue(id, out float original) ? original / _scale : ApplicationThemeMetrics.Find(id)?.Default ?? 0;
    internal static void ApplyPreset(ImGuiStyle* style, string preset)
    {
        var colors = new Span<ImVec4>(&style->Colors, (int)ImGuiCol.ImGuiCol_COUNT);
        bool transparentMenu = colors[(int)ImGuiCol.ImGuiCol_MenuBarBg].w == 0;
        if (preset == "Light") ImGui.StyleColorsLight(ref *style);
        else if (preset is "Dark" or "HighContrast") ImGui.StyleColorsDark(ref *style);
        if (transparentMenu) colors[(int)ImGuiCol.ImGuiCol_MenuBarBg] = default;
        if (preset == "Light") colors[(int)ImGuiCol.ImGuiCol_TextDisabled] = Parse("#425066FF");
        if (preset != "HighContrast") return;
        colors[(int)ImGuiCol.ImGuiCol_Text] = Parse("#FFFFFFFF");
        colors[(int)ImGuiCol.ImGuiCol_TextDisabled] = Parse("#BFBFBFFF");
        colors[(int)ImGuiCol.ImGuiCol_WindowBg] = colors[(int)ImGuiCol.ImGuiCol_PopupBg] = Parse("#000000FF");
        colors[(int)ImGuiCol.ImGuiCol_Border] = Parse("#FFFFFFFF");
        colors[(int)ImGuiCol.ImGuiCol_CheckMark] = colors[(int)ImGuiCol.ImGuiCol_SliderGrabActive] = Parse("#FFFF00FF");
    }
    public float Metric(string id) => WindowThemeRuntime.ActiveAppearance?.Metrics.TryGetValue(id, out float chosen) == true
        ? chosen : GlobalMetric(id);
    public float Size(string id, float fallback) =>
        WindowThemeRuntime.ActiveAppearance?.Metrics.TryGetValue(id, out float chosen) == true ||
        Settings.Metrics.TryGetValue(id, out chosen) ? chosen * _scale : fallback;
    public uint Packed(string id, float alpha = 1)
    {
        var color = Custom(id);
        color.w *= alpha * ImGui.GetStyle()->Alpha;
        return ImGui.ColorConvertFloat4ToU32(in color);
    }

    private static ImVec4 Parse(string value)
    {
        ApplicationThemeColors.TryParse(value, out var color);
        return color;
    }
}
