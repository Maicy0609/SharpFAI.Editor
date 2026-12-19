using ImGui4NET;
using OpenTK.Graphics.OpenGL4;
using SixLabors.ImageSharp;
using DecoderOptions = SixLabors.ImageSharp.Formats.DecoderOptions;
using SixLabors.ImageSharp.PixelFormats;
using Thrust.Graphics;

namespace SharpFAI.Player;

internal sealed unsafe class WindowThemeRuntime : IDisposable
{
    [ThreadStatic] private static WindowThemeRuntime? _current;
    private readonly Dictionary<string, string> _knownWindows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImVec4[]> _presets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Background> _backgrounds = new(StringComparer.Ordinal);
    private WindowThemes? _settings;
    private bool _imagesChanged;
    private WindowTheme? _active;
    private float _scale = 1;

    internal static WindowThemeRuntime? Current => _current;
    internal static ApplicationThemeSettings? ActiveAppearance => _current?._active?.Appearance;
    internal IReadOnlyDictionary<string, string> KnownWindows => _knownWindows;

    internal Frame BeginFrame(WindowThemes settings, float scale = 1)
    {
        _scale = scale;
        if (!ReferenceEquals(_settings, settings) || _imagesChanged)
        {
            _settings = settings;
            _imagesChanged = false;
            var used = settings.Overrides.Values.Select(item => item.BackgroundImage).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (string path in _backgrounds.Keys.Where(path => !used.Contains(path)).ToArray())
            {
                DeleteTexture(_backgrounds[path].Texture);
                _backgrounds.Remove(path);
            }
        }
        var frame = new Frame(_current);
        _current = this;
        return frame;
    }

    internal readonly struct Frame(WindowThemeRuntime? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }

    internal static string WindowId(string title)
    {
        int separator = title.LastIndexOf("###", StringComparison.Ordinal);
        if (separator >= 0) return title[(separator + 3)..];
        separator = title.IndexOf("##", StringComparison.Ordinal);
        return separator >= 0 ? title[(separator + 2)..] : title;
    }

    internal void Register(string title, string? id = null)
    {
        id ??= WindowId(title);
        int hidden = title.IndexOf("##", StringComparison.Ordinal);
        string label = hidden < 0 ? title : title[..hidden];
        _knownWindows[id] = label.Length > 0 ? label : id;
    }

    internal static Scope Push(string title, string? id = null)
    {
        if (_current is not { } host) return default;
        id ??= WindowId(title);
        host.Register(title, id);
        return host.Push(host._settings!.Overrides.GetValueOrDefault(id));
    }

    private Scope Push(WindowTheme? theme)
    {
        var previous = _active;
        _active = theme;
        int colors = 0;
        Dictionary<string, float>? metrics = null;
        if (theme?.Appearance is { } appearance)
        {
            if (appearance.Preset != "Default")
            {
                var palette = PresetColors(appearance.Preset);
                for (int i = 0; i < palette.Length; i++)
                    ImGui.PushStyleColor(i, palette[i]);
                colors = palette.Length;
            }
            foreach (var (id, value) in appearance.Colors)
            {
                if (ApplicationThemeColors.Find(id)?.Style is not { } role ||
                    !ApplicationThemeColors.TryParse(value, out var color)) continue;
                ImGui.PushStyleColor((int)role, color);
                colors++;
            }
            var style = ImGui.GetStyle();
            foreach (var (id, value) in appearance.Metrics)
            {
                if (ApplicationThemeMetrics.Find(id)?.Native != true) continue;
                (metrics ??= new(StringComparer.Ordinal))[id] = ApplicationThemeMetrics.Read(style, id);
                ApplicationThemeMetrics.Write(style, id, value * _scale);
            }
        }
        return new Scope(this, previous, colors, metrics);
    }

    internal readonly struct Scope(WindowThemeRuntime? host, WindowTheme? previous, int colors,
        Dictionary<string, float>? metrics) : IDisposable
    {
        public void Dispose()
        {
            if (host is null) return;
            if (colors != 0) ImGui.PopStyleColor(colors);
            if (metrics is not null)
                foreach (var (id, value) in metrics) ApplicationThemeMetrics.Write(ImGui.GetStyle(), id, value);
            host._active = previous;
        }
    }

    internal ImVec4 Color(ApplicationThemeRuntime global, ApplicationThemeSettings appearance, ThemeColorDefinition role)
    {
        if (appearance.Colors.TryGetValue(role.Id, out var value) && ApplicationThemeColors.TryParse(value, out var color))
            return color;
        if (appearance.Preset == "Default")
            return role.Style is { } native ? global.Color(native) : global.GlobalCustom(role.Id);
        return role.Style is { } style ? PresetColors(appearance.Preset)[(int)style] : ApplicationThemeColors.Custom(appearance, role.Id);
    }

    private ImVec4[] PresetColors(string preset)
    {
        if (_presets.TryGetValue(preset, out var palette)) return palette;
        var style = *ImGui.GetStyle();
        ApplicationThemeRuntime.ApplyPreset(&style, preset);
        palette = new ReadOnlySpan<ImVec4>(&style.Colors, (int)ImGuiCol.ImGuiCol_COUNT).ToArray();
        _presets.Add(preset, palette);
        return palette;
    }

    internal static bool DrawBackground()
    {
        if (_current is not { _active: { BackgroundImage: { } path, BackgroundOpacity: > 0 } theme } host)
            return false;
        var image = host.GetBackground(path);
        if (image.Texture == 0) return false;
        var window = ImGui.GetCurrentContext()->CurrentWindow;
        var min = window->InnerRect.Min;
        var max = window->InnerRect.Max;
        if (max.x <= min.x || max.y <= min.y) return false;
        var layout = ImageLayout(min, max, image.Width / (float)image.Height, theme.BackgroundFit);
        var draw = ImGui.GetWindowDrawList();
        uint tint = ImGui.GetColorU32(new ImVec4 { x = 1, y = 1, z = 1, w = theme.BackgroundOpacity / 100f });
        ImDrawList.AddImageRounded(draw, new ImTextureRef { _TexID = (uint)image.Texture },
            layout.Min, layout.Max, layout.UvMin, layout.UvMax, tint, window->WindowRounding, 0);
        return true;
    }

    internal static (ImVec2 Min, ImVec2 Max, ImVec2 UvMin, ImVec2 UvMax) ImageLayout(
        ImVec2 min, ImVec2 max, float imageAspect, WindowBackgroundFit fit)
    {
        float width = max.x - min.x, height = max.y - min.y;
        float aspect = width / height;
        ImVec2 uvMin = default, uvMax = new() { x = 1, y = 1 };
        if (fit == WindowBackgroundFit.Cover)
        {
            if (imageAspect > aspect) uvMin.x = (1 - aspect / imageAspect) * .5f;
            else uvMin.y = (1 - imageAspect / aspect) * .5f;
            uvMax.x -= uvMin.x;
            uvMax.y -= uvMin.y;
        }
        else if (fit == WindowBackgroundFit.Contain)
        {
            if (imageAspect > aspect)
            {
                float margin = (height - width / imageAspect) * .5f;
                min.y += margin;
                max.y -= margin;
            }
            else
            {
                float margin = (width - height * imageAspect) * .5f;
                min.x += margin;
                max.x -= margin;
            }
        }
        return (min, max, uvMin, uvMax);
    }

    internal Background GetBackground(string path)
    {
        if (_backgrounds.TryGetValue(path, out var image)) return image;
        try
        {
            using var file = File.OpenRead(path);
            var info = Image.Identify(file);
            if ((long)info.Width * info.Height > 64L * 1024 * 1024)
                throw new InvalidDataException("Image exceeds 64 megapixels.");
            file.Position = 0;
            var options = new DecoderOptions
            {
                MaxFrames = 1,
                TargetSize = Math.Max(info.Width, info.Height) > 2048 ? new Size(2048, 2048) : null,
            };
            using var decoded = Image.Load<Rgba32>(options, file);
            byte[] pixels = new byte[decoded.Width * decoded.Height * 4];
            decoded.CopyPixelDataTo(pixels);
            int previous = GL.GetInteger(GetPName.TextureBinding2D);
            try { image = new(ImageDecoder.Upload(pixels, decoded.Width, decoded.Height, false, false), decoded.Width, decoded.Height, null); }
            finally { GL.BindTexture(TextureTarget.Texture2D, previous); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or UnknownImageFormatException or InvalidImageContentException)
        {
            image = new(0, 0, 0, error.Message);
        }
        _backgrounds.Add(path, image);
        _imagesChanged = true;
        return image;
    }

    internal readonly record struct Background(int Texture, int Width, int Height, string? Error);

    private static void DeleteTexture(int texture)
    {
        if (texture != 0) GL.DeleteTexture(texture);
    }

    public void Dispose()
    {
        foreach (var image in _backgrounds.Values) DeleteTexture(image.Texture);
        _backgrounds.Clear();
    }
}
