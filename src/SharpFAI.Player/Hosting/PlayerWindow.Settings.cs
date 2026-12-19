using ImGui4NET;
using SharpFAI.Player.Desktop;

namespace SharpFAI.Player;

internal sealed unsafe partial class PlayerWindow
{
    private readonly ApplicationSettingsStore _settingsStore = ApplicationSettingsStore.ForApplication(editor: false);
    private readonly ApplicationSettingsWindow _settingsWindow = new();
    private readonly ApplicationThemeRuntime _uiTheme = new();
    private readonly WindowThemeRuntime _windowThemes = new();
    private readonly ApplicationWindowModeController _windowMode = new();
    private readonly DisplayFrameLimit _displayFrameLimit = new();
    private ApplicationSettings _applicationSettings = ApplicationSettings.PlayerDefaults;
    private ApplicationSettings? _pendingApplicationSettings;

    private void LoadApplicationSettings()
    {
        if (ExportRequest is not null || IsCommandLineCapture)
        {
            _renderer.EnableAudioOutput = false;
            _renderer.SkipAudio = SkipAudioFromCommandLine;
            _renderer.ApplyVisualSettings(WithCommandLineColors(ApplicationSettings.PlayerDefaults));
            return;
        }

        _applicationSettings = _settingsStore.Load();
        _audioCalibration.DelayChanged += SaveCalibratedAudioDelay;
        ApplyApplicationSettings();
    }

    private void ApplyApplicationSettings()
    {
        _windowMode.ApplySettings(this, _applicationSettings);
        _applicationSettings.ApplyFramePacing(this);
        _renderer.SkipAudio = SkipAudioFromCommandLine || _applicationSettings.SkipAudio;
        _renderer.AudioDelayMs = _applicationSettings.AudioDelayMs;
        _renderer.ApplyVisualSettings(WithCommandLineColors(_applicationSettings));
        _renderer.SetPlaybackOutputVolumes(_applicationSettings.MasterVolume, _applicationSettings.MusicVolume,
            _applicationSettings.HitsoundVolume);
        _audioCalibration.SetOutputVolume(_applicationSettings.MasterVolume);
    }

    private void SaveCalibratedAudioDelay(int milliseconds)
    {
        _applicationSettings = _applicationSettings with { AudioDelayMs = milliseconds };
        _settingsStore.TrySave(_applicationSettings);
    }

    private void ApplyPendingApplicationSettings()
    {
        bool settingsChanged = _pendingApplicationSettings is not null;
        if (_pendingApplicationSettings is { } settings)
        {
            _pendingApplicationSettings = null;
            _applicationSettings = settings;
            ApplyApplicationSettings();
        }
        var mode = _windowMode.ApplyPending(this);
        if (mode is { } current)
        {
            _applicationSettings = _applicationSettings with { WindowMode = current };
            if (ExportRequest is null && !IsCommandLineCapture)
                _settingsStore.TrySave(_applicationSettings);
        }
        if (ExportRequest is null && !IsCommandLineCapture)
            _displayFrameLimit.Update(this, _applicationSettings, settingsChanged || mode.HasValue);
    }

    private ApplicationSettings WithCommandLineColors(ApplicationSettings settings) => settings with
    {
        FirePlanetColor = FireColorFromCommandLine ?? settings.FirePlanetColor,
        IcePlanetColor = IceColorFromCommandLine ?? settings.IcePlanetColor,
        UseOriginalPlanetTrail = OriginalTrailFromCommandLine || settings.UseOriginalPlanetTrail,
        CameraFilters = NoFiltersFromCommandLine ? false : settings.CameraFilters,
        ScreenEffects = NoFiltersFromCommandLine ? false : settings.ScreenEffects,
    };

    private void DrawSettingsMenuItem(bool rendering)
    {
        if (ImGui.MenuItem("设置", null, 0, (byte)(rendering ? 0 : 1)) == 0)
            return;

        if (_renderer.ManualPlayEnabled)
        {
            _renderer.Pause();
            _renderer.PlayInput.ReleaseAll(_clock.Elapsed.TotalSeconds);
        }
        _panning = _pressPending = false;
        foreach (string title in new[] { "关卡##level", "播放性能###playback-performance", "视频渲染###video-render",
                     "音画校准###audio-calibration", "软件更新###application-update" })
            _windowThemes.Register(title);
        _settingsWindow.Open(_applicationSettings);
    }

    private bool TryApplyApplicationSettings(ApplicationSettings settings)
    {
        if (!_settingsStore.TrySave(settings))
            return false;

        _pendingApplicationSettings = settings;
        return true;
    }
}
