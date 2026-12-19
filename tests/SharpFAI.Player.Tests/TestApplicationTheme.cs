using ImGui4NET;

namespace SharpFAI.Player.Tests;

public sealed class TestApplicationTheme
{
    [TestCase("#123456", "#123456FF")]
    [TestCase("aabbcc80", "#AABBCC80")]
    [TestCase(" #00112200 ", "#00112200")]
    public void ColorsPreserveRgbAndAlpha(string input, string expected)
    {
        Assert.That(ApplicationThemeColors.TryParse(input, out var color), Is.True);
        Assert.That(ApplicationThemeColors.Format(color), Is.EqualTo(expected));
    }

    [TestCase(null), TestCase("#bad"), TestCase("#GG0011"), TestCase("1234567"), TestCase("-12345")]
    public void InvalidColorsAreRejected(string? value) =>
        Assert.That(ApplicationThemeColors.TryParse(value, out _), Is.False);

    [Test]
    public void SavingAndReloadingThemePreservesOtherPreferencesAndValueEquality()
    {
        var directory = Directory.CreateTempSubdirectory("sharpfai-theme-");
        try
        {
            var theme = new ApplicationThemeSettings { Preset = "Light" }
                .WithColor("Text", "#123456FF").WithColor("GlassTint", "#789ABC80")
                .WithMetric("WindowRounding", 22).WithMetric("SettingsWidth", 1000);
            var windows = new WindowThemes().With("palette", new WindowTheme
            {
                Appearance = new ApplicationThemeSettings { Preset = "Dark" }.WithColor("Button", "#12345678"),
                BackgroundImage = Path.Combine(directory.FullName, "background.png"),
                BackgroundOpacity = 62,
                BackgroundFit = WindowBackgroundFit.Contain,
            });
            var settings = ApplicationSettings.EditorDefaults with
                { Theme = theme, WindowThemes = windows, MasterVolume = 37, UiScale = 1.5f };
            var store = new ApplicationSettingsStore(Path.Combine(directory.FullName, "editor-settings.json"), ApplicationSettings.EditorDefaults);
            Assert.That(store.TrySave(settings), Is.True);
            var loaded = store.Load();
            Assert.That(loaded, Is.EqualTo(settings));
            Assert.That(loaded.Theme.GetHashCode(), Is.EqualTo(theme.GetHashCode()));
            Assert.That(loaded.WindowThemes.GetHashCode(), Is.EqualTo(windows.GetHashCode()));
            Assert.That(File.ReadAllText(Path.Combine(directory.FullName, "editor-settings.json")), Does.Contain("#789ABC80"));
            var changed = theme.WithColor("Text", "#FFFFFFFF");
            Assert.That(theme.Colors["Text"], Is.EqualTo("#123456FF"), "Draft edits must not mutate saved settings.");
            Assert.That(changed.WithColor("Text", "#123456FF"), Is.EqualTo(theme));
            Assert.That(changed.WithColor("Text", null).Colors.ContainsKey("Text"), Is.False);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public void InvalidDimensionsAreClampedAndEditsDoNotMutateTheSavedTheme()
    {
        var saved = new ApplicationThemeSettings().WithMetric("WindowRounding", 12);
        var edited = saved.WithMetric("WindowRounding", -20).WithMetric("SettingsWidth", 10000)
            .WithMetric("FramePaddingX", float.NaN).WithMetric("Unknown", 8).Normalize();
        Assert.That(saved.Metrics["WindowRounding"], Is.EqualTo(12));
        Assert.That(edited.Metrics["WindowRounding"], Is.Zero);
        Assert.That(edited.Metrics["SettingsWidth"], Is.EqualTo(1800));
        Assert.That(edited.Metrics.ContainsKey("FramePaddingX"), Is.False);
        Assert.That(edited.Metrics.ContainsKey("Unknown"), Is.False);
        Assert.That(saved.WithMetric("WindowRounding", null), Is.EqualTo(new ApplicationThemeSettings()));
    }

    [Test]
    public void NormalizationDropsInvalidOverridesWithoutDiscardingTheRestOfTheSettings()
    {
        var theme = new ApplicationThemeSettings
        {
            Preset = "light",
            Colors = new() { ["Button"] = "aabbcc", ["Text"] = "invalid", ["Unknown"] = "#FFFFFF" },
        }.Normalize();
        Assert.That(theme.Preset, Is.EqualTo("Light"));
        Assert.That(theme.Colors, Is.EquivalentTo(new Dictionary<string, string> { ["Button"] = "#AABBCCFF" }));
        Assert.That(new ApplicationThemeSettings { Preset = "unknown", Colors = null! }.Normalize(), Is.EqualTo(new ApplicationThemeSettings()));
        Assert.That((ApplicationSettings.EditorDefaults with { Theme = null! }).Normalize().Theme, Is.EqualTo(new ApplicationThemeSettings()));
    }

    [Test, NonParallelizable]
    public unsafe void WindowOverridesInheritGlobalSettingsAndRestoreTheStyleAfterDrawing()
    {
        var context = ImGui.CreateContext();
        try
        {
            var global = new ApplicationThemeRuntime();
            global.Apply(new ApplicationThemeSettings().WithColor("Text", "#224466FF").WithMetric("WindowRounding", 8));
            var configured = new WindowTheme
            {
                Appearance = new ApplicationThemeSettings().WithColor("Text", "#FF3300FF")
                    .WithColor("GlassTint", "#334455FF").WithMetric("WindowRounding", 12),
            };
            using var runtime = new WindowThemeRuntime();
            using var frame = runtime.BeginFrame(new WindowThemes().With("panel", configured));
            using (WindowThemeRuntime.Push("面板###panel"))
            {
                Assert.That(TextColor(), Is.EqualTo("#FF3300FF"));
                Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(12));
                Assert.That(ApplicationThemeColors.Format(global.Custom("GlassTint")), Is.EqualTo("#334455FF"));
            }
            using (WindowThemeRuntime.Push("Other###other"))
            {
                Assert.That(TextColor(), Is.EqualTo("#224466FF"));
                Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(8));
            }
            Assert.That(runtime.KnownWindows["panel"], Is.EqualTo("面板"));
            using (WindowThemeRuntime.Push("Panel###panel")) Assert.That(TextColor(), Is.EqualTo("#FF3300FF"));
        }
        finally { ImGui.DestroyContext(context); }

        static string TextColor() => ApplicationThemeColors.Format(*ImGui.GetStyleColorVec4((int)ImGuiCol.ImGuiCol_Text));
    }

    [TestCase(WindowBackgroundFit.Cover, 0, .25f)]
    [TestCase(WindowBackgroundFit.Contain, 25, 0)]
    [TestCase(WindowBackgroundFit.Stretch, 0, 0)]
    public void WindowImageFitsWithoutChangingItsConfiguredBounds(WindowBackgroundFit fit, float top, float leftUv)
    {
        var layout = WindowThemeRuntime.ImageLayout(default, new ImVec2 { x = 100, y = 100 }, 2, fit);
        Assert.That(layout.Min.y, Is.EqualTo(top));
        Assert.That(layout.Max.y, Is.EqualTo(100 - top));
        Assert.That(layout.UvMin.x, Is.EqualTo(leftUv));
        Assert.That(layout.UvMax.x, Is.EqualTo(1 - leftUv));
    }

    [Test, NonParallelizable]
    public unsafe void SwitchingAndCancellingThemesRestoresTheHostPaletteAndCustomEditorColors()
    {
        var context = ImGui.CreateContext();
        try
        {
            ImGui.StyleColorsDark();
            var original = *ImGui.GetStyleColorVec4((int)ImGuiCol.ImGuiCol_Button);
            float originalRounding = ImGui.GetStyle()->WindowRounding;
            var theme = new ApplicationThemeRuntime();
            theme.CaptureDefaults();
            theme.Apply(new ApplicationThemeSettings { Preset = "Light" }.WithColor("Button", "#12345678")
                .WithColor("TimelinePlayhead", "#2468AC00").WithMetric("WindowRounding", 12), scale: 2);
            Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(24));
            Assert.That(ApplicationThemeColors.Format(theme.Color(ImGuiCol.ImGuiCol_Button)), Is.EqualTo("#12345678"));
            Assert.That(ApplicationThemeColors.Format(theme.Custom("TimelinePlayhead")), Is.EqualTo("#2468AC00"));
            Assert.That(ApplicationThemeColors.Format(theme.Custom("GlassTint")), Is.EqualTo("#F0F3F8FF"));
            // Simulate the glass layer's frame-local alpha and a subsequent cancellation.
            ImGui.GetStyleColorVec4((int)ImGuiCol.ImGuiCol_Button)->w = 0;
            theme.Apply(new());
            Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(originalRounding));
            Assert.That(ApplicationThemeColors.Format(theme.Color(ImGuiCol.ImGuiCol_Button)), Is.EqualTo(ApplicationThemeColors.Format(original)));
            Assert.That(ApplicationThemeColors.Format(theme.Custom("GlassTint")), Is.EqualTo("#0F1522FF"));
        }
        finally { ImGui.DestroyContext(context); }
    }
}
