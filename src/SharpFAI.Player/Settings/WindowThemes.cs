namespace SharpFAI.Player;

public enum WindowBackgroundFit { Cover, Contain, Stretch }

public sealed record WindowTheme
{
    public ApplicationThemeSettings Appearance { get; init; } = new();
    public string? BackgroundImage { get; init; }
    public WindowBackgroundFit BackgroundFit { get; init; }
    public int BackgroundOpacity { get; init; } = 35;

    internal WindowTheme Normalize() => this with
    {
        Appearance = (Appearance ?? new()).Normalize(),
        BackgroundImage = string.IsNullOrWhiteSpace(BackgroundImage) ? null : BackgroundImage,
        BackgroundFit = Enum.IsDefined(BackgroundFit) ? BackgroundFit : WindowBackgroundFit.Cover,
        BackgroundOpacity = Math.Clamp(BackgroundOpacity, 0, 100),
    };
}

public sealed record WindowThemes
{
    public Dictionary<string, WindowTheme> Overrides { get; init; } = new(StringComparer.Ordinal);

    internal WindowThemes Normalize()
    {
        var overrides = new Dictionary<string, WindowTheme>(StringComparer.Ordinal);
        foreach (var (id, value) in Overrides ?? [])
        {
            if (string.IsNullOrWhiteSpace(id) || value is null) continue;
            var theme = value.Normalize();
            if (theme != new WindowTheme()) overrides[id] = theme;
        }
        return new() { Overrides = overrides };
    }

    internal WindowThemes With(string id, WindowTheme? theme)
    {
        var overrides = new Dictionary<string, WindowTheme>(Overrides, StringComparer.Ordinal);
        if (theme is null || theme == new WindowTheme()) overrides.Remove(id);
        else overrides[id] = theme;
        return new() { Overrides = overrides };
    }

    public bool Equals(WindowThemes? other) => other is not null &&
        (ReferenceEquals(Overrides, other.Overrides) || Overrides is not null && other.Overrides is not null &&
            Overrides.Count == other.Overrides.Count && Overrides.All(pair =>
                other.Overrides.TryGetValue(pair.Key, out var theme) && pair.Value == theme));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var pair in (Overrides ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            hash.Add(pair.Key, StringComparer.Ordinal);
            hash.Add(pair.Value);
        }
        return hash.ToHashCode();
    }
}
