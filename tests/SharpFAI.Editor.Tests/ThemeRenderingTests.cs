using System.Globalization;
using System.Reflection;
using ImGui4NET;
using NUnit.Framework;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Inspector;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Remote;
using SharpFAI.ModApi;
using SharpFAI.Player;
using SharpFAI.Player.AudioOutput;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace SharpFAI.Editor.Tests;

public sealed class ThemeRenderingTests
{
    [TestCase(false), TestCase(true), Explicit("Requires desktop OpenGL."), NonParallelizable, Apartment(ApartmentState.STA)]
    public unsafe void ThemePreviewsCancelsAppliesAndRestartsWithColorsAndDimensions(bool touch)
    {
        string directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "ThemeSmoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string? previousData = Environment.GetEnvironmentVariable("SHARPFAI_DATA_DIRECTORY");
        string? previousSettings = Environment.GetEnvironmentVariable("SHARPFAI_SETTINGS_FILE");
        bool checkThread = GLFWProvider.CheckForMainThread;
        var language = L.Language;
        EditorWindow? window = null;
        bool loaded = false;
        try
        {
            Environment.SetEnvironmentVariable("SHARPFAI_DATA_DIRECTORY", directory);
            Environment.SetEnvironmentVariable("SHARPFAI_SETTINGS_FILE", null);
            GLFWProvider.CheckForMainThread = false;
            L.Language = CultureInfo.GetCultureInfo("zh-Hans");
            PlaybackAudio.Configure(typeof(EditorWindow).Assembly, true);
            Start();
            var settings = Get<ApplicationSettingsWindow>("_settingsWindow");
            var original = Get<ApplicationSettings>("_applicationSettings");
            float originalRounding = ImGui.GetStyle()->WindowRounding;
            AssertMenuBackgrounds();
            var theme = new ApplicationThemeSettings { Preset = "Light" }.WithColor("CheckMark", "#9444CCFF")
                .WithColor("GlassTint", "#E8F0F8FF").WithColor("TimelinePlayhead", "#22AA44FF")
                .WithMetric("WindowRounding", 22).WithMetric("FrameRounding", 12)
                .WithMetric("WindowBorderSize", 2).WithMetric("DockingSeparatorSize", 2)
                .WithMetric("SettingsWidth", 1000).WithMetric("SettingsHeight", 700);
            settings.Open(original);
            SetSettings("_page", Enum.Parse(typeof(ApplicationSettingsWindow).GetNestedType("Page", BindingFlags.NonPublic)!, "Theme"));
            string backgroundPath = Path.Combine(directory, "window-background.png");
            using (var background = new Image<Rgba32>(240, 100, new Rgba32(12, 86, 145)))
                background.SaveAsPng(backgroundPath);
            var windowThemes = original.WindowThemes.With("application-settings", new WindowTheme
            {
                Appearance = new ApplicationThemeSettings().WithMetric("WindowRounding", 28).WithColor("CheckMark", "#EE7711FF"),
                BackgroundImage = backgroundPath,
                BackgroundOpacity = 65,
            });
            SetSettings("_themeWindow", "application-settings");
            SetSettings("_draft", original with { Theme = theme, WindowThemes = windowThemes });
            Frames();
            Assert.That(Get<ApplicationSettings>("_applicationSettings"), Is.EqualTo(original), "Preview must not commit settings.");
            Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(22 * (touch ? 2 : 1)));
            var settingsPopup = ImGui.FindWindowByName("###application-settings");
            Assert.That(settingsPopup == null, Is.False);
            Assert.That(settingsPopup->WindowRounding, Is.EqualTo(28 * (touch ? 2 : 1)));
            var image = Get<WindowThemeRuntime>("_windowThemes").GetBackground(backgroundPath);
            Assert.That(image.Texture, Is.GreaterThan(0));
            Assert.That(settingsPopup->DrawList->CmdBuffer.Data != null, Is.True);
            var commands = new ReadOnlySpan<ImDrawCmd>(settingsPopup->DrawList->CmdBuffer.Data, settingsPopup->DrawList->CmdBuffer.Size);
            bool painted = false;
            foreach (var command in commands) painted |= command.TexRef._TexID == (uint)image.Texture;
            Assert.That(painted, Is.True, "The image must be submitted on the window draw list.");
            Save("colors-preview.png");
            SetSettings("_themeSection", "Metrics");
            Frames();
            Save("sizes-preview.png");
            Send(new(EditorWindowInputKind.Key, KeyCode: "Escape", Down: true));
            Send(new(EditorWindowInputKind.Key, KeyCode: "Escape", Down: false));
            Frames();
            Assert.That(settings.IsOpen, Is.False);
            Assert.That(Get<ApplicationSettings>("_applicationSettings"), Is.EqualTo(original));
            Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(originalRounding));

            settings.Open(original);
            SetSettings("_draft", original with { Theme = original.Theme.WithMetric("WindowRounding", 0)
                .WithMetric("WindowBorderSize", 0) });
            Frames();
            Assert.That(ImGui.GetStyle()->WindowRounding, Is.Zero);
            Assert.That(ImGui.GetStyle()->WindowBorderSize, Is.Zero);
            Save("zero-rounding-preview.png");
            SetSettings("_draft", original with { Theme = theme });
            Frames();
            var popup = ImGui.FindWindowByName("###application-settings");
            Assert.That(popup == null, Is.False);
            float x = popup->Pos.x + popup->Size.x - popup->WindowPadding.x - 45 * (touch ? 2 : 1);
            float y = popup->Pos.y + popup->Size.y - popup->WindowPadding.y - ImGui.GetFrameHeight() * .5f;
            Send(new(EditorWindowInputKind.Move, X: x / window!.ClientSize.X, Y: y / window.ClientSize.Y));
            Send(new(EditorWindowInputKind.Button, X: x / window.ClientSize.X, Y: y / window.ClientSize.Y, Down: true));
            Send(new(EditorWindowInputKind.Button, X: x / window.ClientSize.X, Y: y / window.ClientSize.Y, Down: false));
            Frames();
            Assert.That(settings.IsOpen, Is.False, "Clicking Apply must save and close the theme editor.");
            Assert.That(Get<ApplicationSettings>("_applicationSettings").Theme, Is.EqualTo(theme));
            Assert.That(new ApplicationSettingsStore(Path.Combine(directory, "editor-settings.json"), ApplicationSettings.EditorDefaults)
                .Load().Theme, Is.EqualTo(theme));
            Save("applied.png");
            Stop();
            Start();
            Assert.That(Get<ApplicationSettings>("_applicationSettings").Theme, Is.EqualTo(theme));
            Assert.That(ApplicationThemeColors.Format(Get<ApplicationThemeRuntime>("_uiTheme").Custom("GlassTint")), Is.EqualTo("#E8F0F8FF"));
            Assert.That(ImGui.GetStyle()->WindowRounding, Is.EqualTo(touch ? 44 : 22));
            Assert.That(GL.GetError(), Is.EqualTo(ErrorCode.NoError));
            Save("restarted.png");
        }
        finally
        {
            Stop();
            GLFWProvider.CheckForMainThread = checkThread;
            Environment.SetEnvironmentVariable("SHARPFAI_DATA_DIRECTORY", previousData);
            Environment.SetEnvironmentVariable("SHARPFAI_SETTINGS_FILE", previousSettings);
            L.Language = language;
        }

        void Start()
        {
            var document = new EditorDocument();
            document.InsertTiles(0, [0, 90, 90, 180]);
            window = new(new NativeWindowSettings
            {
                ClientSize = new(1440, 860), StartVisible = false, StartFocused = false,
                APIVersion = new Version(4, 1), Profile = ContextProfile.Core,
            }, new EditorCatalog(null), document, "zh-Hans") { DisableMods = true };
            window.MakeCurrent();
            Invoke("OnLoad");
            loaded = true;
            if (touch)
            {
                ImGui.GetIO()->ConfigFlags |= (int)ImGuiConfigFlags.ImGuiConfigFlags_IsTouchScreen;
                Invoke("ApplyUiScale", 2f);
            }
            Frames(8);
        }
        void Stop()
        {
            if (loaded) Invoke("OnUnload");
            loaded = false;
            window?.Dispose();
            window = null;
        }
        void Invoke(string name, params object[] args)
        {
            try { typeof(EditorWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args); }
            catch (TargetInvocationException error) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw(); }
        }
        T Get<T>(string name) => (T)typeof(EditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        void Set(string name, object value) => typeof(EditorWindow)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
        void AssertMenuBackgrounds()
        {
            var original = Get<ApplicationSettings>("_applicationSettings");
            var appearance = Get<GlassWorkspacePreferences>("_glassPreferences");
            try
            {
                foreach (bool windowed in new[] { false, true })
                {
                    Set("_glassPreferences", appearance with { Opacity = 1, WindowedCanvas = windowed });
                    foreach (string preset in ApplicationThemeColors.Presets.Append("Custom"))
                    {
                        var theme = preset == "Custom"
                            ? new ApplicationThemeSettings().WithColor("MenuBarBg", "#992266FF")
                            : new ApplicationThemeSettings { Preset = preset };
                        Set("_applicationSettings", original with { Theme = theme });
                        Frames(20);
                        var menu = ImGui.FindWindowByName("###glass-menu");
                        int x = (int)(menu->Pos.x + menu->Size.x * .4f);
                        int top = (int)(menu->Pos.y + 6 * (touch ? 2 : 1));
                        int bottom = (int)(menu->Pos.y + menu->Size.y - 6 * (touch ? 2 : 1));
                        using var image = Capture();
                        var upper = image[x, top];
                        var lower = image[x, bottom];
                        string label = $"{preset}, windowed={windowed}, touch={touch}";
                        Assert.That(Math.Abs(upper.R - lower.R) + Math.Abs(upper.G - lower.G) + Math.Abs(upper.B - lower.B),
                            Is.LessThanOrEqualTo(3), $"The entire menu capsule must share one background: {label}.");
                        if (preset == "Custom")
                        {
                            Assert.That(lower.R, Is.EqualTo(0x99).Within(1), label);
                            Assert.That(lower.G, Is.EqualTo(0x22).Within(1), label);
                            Assert.That(lower.B, Is.EqualTo(0x66).Within(1), label);
                        }
                        else
                        {
                            var runtime = Get<ApplicationThemeRuntime>("_uiTheme");
                            Assert.That(runtime.Color(ImGuiCol.ImGuiCol_MenuBarBg).w, Is.Zero,
                                $"Presets must retain the transparent glass menu: {label}.");
                            var glass = runtime.Custom("GlassTint");
                            Assert.That(lower.R, Is.EqualTo(glass.x * 255).Within(1), label);
                            Assert.That(lower.G, Is.EqualTo(glass.y * 255).Within(1), label);
                            Assert.That(lower.B, Is.EqualTo(glass.z * 255).Within(1), label);
                        }
                        string path = Path.Combine(directory, $"menu-{preset}-{(windowed ? "windowed" : "fullscreen")}.png");
                        image.SaveAsPng(path);
                        TestContext.AddTestAttachment(path);
                    }
                }
            }
            finally
            {
                Set("_applicationSettings", original);
                Set("_glassPreferences", appearance);
                Frames();
            }
        }
        void SetSettings(string name, object value) => typeof(ApplicationSettingsWindow)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Get<ApplicationSettingsWindow>("_settingsWindow"), value);
        void Frame() => Invoke("OnRenderFrame", new FrameEventArgs(1d / 60));
        void Frames(int count = 4) { for (int i = 0; i < count; i++) Frame(); }
        void Send(EditorWindowInput input)
        {
            using var stream = Get<EditorWindowStream>("_windowStream").TryOpen()!;
            stream.SendInputAsync(input, default).AsTask().GetAwaiter().GetResult();
            Frame();
        }
        Image<Rgba32> Capture()
        {
            using var stream = Get<EditorWindowStream>("_windowStream").TryOpen()!;
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var capture = stream.CaptureAsync(cancel.Token).AsTask();
            Frame();
            var frame = capture.GetAwaiter().GetResult();
            return Image.LoadPixelData<Rgba32>(frame.Data, frame.Width, frame.Height);
        }
        void Save(string name)
        {
            using var image = Capture();
            string path = Path.Combine(directory, name);
            image.SaveAsPng(path);
            TestContext.AddTestAttachment(path);
        }
    }
}
