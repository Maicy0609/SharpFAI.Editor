using System.Text;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using ImGui4NET;
using SharpFAI.Editor.Android.Host;
using SharpFAI.Editor.Android.Platform;
using SharpFAI.Editor.Android.Ui;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace SharpFAI.Editor.Android;

[Activity(
    Name = "cn.starray.sharpfai.MainActivity",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    Theme = "@style/SharpFaiTheme",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
                           ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataMimeTypes = ["application/zip", "application/x-zip", "application/x-zip-compressed",
        "application/adofai", "application/x-adofai", "application/octet-stream", "application/json", "text/plain"])]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"], DataHosts = ["*"], DataMimeType = "*/*",
    DataPathPatterns = [@".*\.adofai", @".*\..*\.adofai", @".*\..*\..*\.adofai",
        @".*\.zip", @".*\..*\.zip", @".*\..*\..*\.zip", @".*\.ADOFAI", @".*\.ZIP"])]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"], DataHosts = ["*"],
    DataPathPatterns = [@".*\.adofai", @".*\..*\.adofai", @".*\..*\..*\.adofai",
        @".*\.zip", @".*\..*\.zip", @".*\..*\..*\.zip", @".*\.ADOFAI", @".*\.ZIP"])]
public sealed class MainActivity : Activity, ISurfaceHolderCallback, Choreographer.IFrameCallback,
    View.IOnTouchListener, View.IOnGenericMotionListener, View.IOnFocusChangeListener
{
    private const string LogTag = "SharpFAIAndroid";
    private EditorAndroidApplication _app = null!;
    private AndroidLevelOpener _levelOpener = null!;
    private readonly CancellationTokenSource _openCancellation = new();
    private readonly SemaphoreSlim _openSerial = new(1);
    private string? _openedUri, _openedPath;
    private ImGuiSurfaceView? _view;
    private TextSelectionMenu? _textMenu;
    private long _longPressStart;
    private float _touchX, _touchY;
    private int _touchSlop;
    private Surface? _surface;
    private RenderSession? _session;
    private bool _resumed, _framePosted;
    private int _width, _height, _notifiedWidth, _notifiedHeight;
    private int _pointer = -1;
    private readonly HashSet<int> _manualTouchPointers = [];
    private bool _pinching;
    private float _pinchDistance;
    private readonly HashSet<ImGuiKey> _pressedKeys = new();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.Fullscreen | WindowManagerFlags.KeepScreenOn);
        var storage = new AndroidStorage(this);
        try
        {
            storage.EnsureSharedDirectories();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogTag, error.Message);
        }

        System.Environment.SetEnvironmentVariable("SHARPFAI_DATA_DIRECTORY", storage.SharedDirectory);
        System.Environment.SetEnvironmentVariable("SHARPFAI_SETTINGS_FILE",
            System.IO.Path.Combine(storage.SharedDirectory, "Settings.json"));
        System.Environment.SetEnvironmentVariable("SHARPFAI_MODS_DIR",
            System.IO.Path.Combine(storage.SharedDirectory, "Mods"));
        if (!storage.HasExternalStoragePermission)
            storage.RequestExternalStoragePermission();
        _app = new EditorAndroidApplication(storage, Resources?.DisplayMetrics?.Density ?? 1f);
        _app.Create();
        _levelOpener = new AndroidLevelOpener(storage);
        ApplyImmersiveMode();
        StartRenderer();
        _openedUri = savedInstanceState?.GetString("opened-level-uri");
        _openedPath = savedInstanceState?.GetString("opened-level-path");
        if (_openedUri == Intent?.DataString && _openedPath is not null && File.Exists(_openedPath))
            _app.OpenLevel(_openedPath);
        else
            OpenLevelIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        OpenLevelIntent(intent);
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        outState.PutString("opened-level-uri", _openedUri);
        outState.PutString("opened-level-path", _openedPath);
        base.OnSaveInstanceState(outState);
    }

    private async void OpenLevelIntent(Intent? intent)
    {
        if (intent?.Action != Intent.ActionView || intent.Data is not { } uri) return;
        CancellationToken token = _openCancellation.Token;
        try
        {
            await _openSerial.WaitAsync(token);
            try
            {
                Toast.MakeText(this, "正在打开谱面…", ToastLength.Short)?.Show();
                string? mimeType = intent.Type;
                string path = await Task.Run(() => _levelOpener.OpenAsync(uri, mimeType, token), token);
                token.ThrowIfCancellationRequested();
                _app.OpenLevel(path);
                _openedUri = uri.ToString();
                _openedPath = path;
            }
            finally { _openSerial.Release(); }
        }
        catch (System.OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warn(LogTag, error.ToString());
            if (!token.IsCancellationRequested)
                Toast.MakeText(this, $"无法打开谱面：{error.Message}", ToastLength.Long)?.Show();
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions,
        global::Android.Content.PM.Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == AndroidStorage.PermissionRequestCode &&
            grantResults.Length > 0 &&
            grantResults.All(result => result == global::Android.Content.PM.Permission.Granted))
            Recreate();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        _app.OnResume();
        ScheduleFrame();
    }

    protected override void OnPause()
    {
        _resumed = false;
        StopRendering();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _openCancellation.Cancel();
        try
        {
            try { DetachSurface(); }
            finally { _app.Dispose(); }
        }
        finally
        {
            base.OnDestroy();
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus)
            ApplyImmersiveMode();
        else
            CancelInput();
    }

    public void OnFocusChange(View? view, bool hasFocus)
    {
        if (!hasFocus && view == _view)
            CancelInput();
    }

    private void StartRenderer()
    {
        DetachSurface();
        var view = new ImGuiSurfaceView(this, CommitText, PressImeKey);
        _view = view;
        _touchSlop = ViewConfiguration.Get(this)!.ScaledTouchSlop;
        _textMenu = new TextSelectionMenu(view, (id, key) => _session?.TextShortcut(id, key));
        view.Holder!.SetFormat(Format.Rgba8888);
        view.Holder.AddCallback(this);
        view.SetOnTouchListener(this);
        view.SetOnGenericMotionListener(this);
        view.OnFocusChangeListener = this;

        var layout = new FrameLayout(this);
        layout.AddView(view, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        SetContentView(layout, new ViewGroup.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        view.RequestFocus();
    }

    private void ApplyImmersiveMode()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            Window?.SetDecorFitsSystemWindows(false);
        if (Window?.DecorView is { } decor)
            decor.SystemUiFlags =
                SystemUiFlags.Fullscreen |
                SystemUiFlags.HideNavigation |
                SystemUiFlags.ImmersiveSticky |
                SystemUiFlags.LayoutFullscreen |
                SystemUiFlags.LayoutHideNavigation |
                SystemUiFlags.LayoutStable;
    }

    private void DetachSurface()
    {
        StopRendering();
        _textMenu?.Dispose();
        _textMenu = null;
        if (_view is { } view)
        {
            view.Holder?.RemoveCallback(this);
            view.SetOnTouchListener(null);
            view.SetOnGenericMotionListener(null);
            view.OnFocusChangeListener = null;
            _view = null;
        }
        _surface = null;
        _width = _height = 0;
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        _surface = holder.Surface;
        ScheduleFrame();
    }

    public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
    {
        _surface = holder.Surface;
        _width = width;
        _height = height;
        ScheduleFrame();
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        _surface = null;
        _width = _height = 0;
        StopRendering();
    }

    private bool CanRender => _resumed && _surface is { IsValid: true } && _width > 0 && _height > 0;

    private void ScheduleFrame()
    {
        if (!_framePosted && CanRender)
        {
            Choreographer.Instance!.PostFrameCallback(this);
            _framePosted = true;
        }
    }

    public void DoFrame(long frameTimeNanos)
    {
        _framePosted = false;
        if (!CanRender)
            return;
        try
        {
            if (_width != _notifiedWidth || _height != _notifiedHeight)
            {
                _app.Resize(_width, _height);
                (_notifiedWidth, _notifiedHeight) = (_width, _height);
            }
            _session ??= new RenderSession(this, _surface!, _width, _height,
                Resources?.DisplayMetrics?.Density ?? 1f, _app);
            _session.Render(_width, _height);
            bool longPressed = _longPressStart != 0 &&
                Stopwatch.GetElapsedTime(_longPressStart).TotalMilliseconds >= ViewConfiguration.LongPressTimeout;
            if (longPressed)
            {
                _longPressStart = 0;
                _session.SelectWord();
            }
            TextEditorState editor = _session.GetTextEditor();
            bool editing = _view is { HasFocus: true } && HasWindowFocus;
            bool manualKeyboard = _app.WantsSoftKeyboard;
            bool textEditing = editing && editor.Id != 0 && !editor.ReadOnly;
            _view?.SetImeWanted(manualKeyboard || textEditing,
                manualKeyboard ? false : editor.Multiline,
                manualKeyboard ? false : editor.Password,
                manualKeyboard ? 1u : editor.Id,
                manualKeyboard);
            _textMenu?.Update(editing ? editor : default, _pointer != -1 && !longPressed);
            ScheduleFrame();
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, ex.ToString());
            Toast.MakeText(this, $"OpenGL ES 3.0: {ex.Message}", ToastLength.Long)?.Show();
            Finish();
        }
    }

    private void StopRendering()
    {
        if (_framePosted)
        {
            Choreographer.Instance!.RemoveFrameCallback(this);
            _framePosted = false;
        }
        _view?.SetImeWanted(false, false);
        _textMenu?.Update(default, false);
        RenderSession? session = _session;
        try
        {
            try { CancelInput(); }
            finally
            {
                _session = null;
                session?.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, ex.ToString());
        }
    }

    private void CancelInput()
    {
        CancelTouch();
        if (_session is not null) _app.CancelGameplayInput();
        _session?.KeyModifiers(false, false, false, false);
        foreach (ImGuiKey key in _pressedKeys)
            _session?.Key(key, false);
        _pressedKeys.Clear();
    }

    private void CancelTouch()
    {
        _longPressStart = 0;
        _pinching = false;
        _pinchDistance = 0;
        if (_manualTouchPointers.Count > 0)
        {
            _app.CancelManualTouches();
            _manualTouchPointers.Clear();
        }
        if (_pointer == -1)
            return;
        _pointer = -1;
        _session?.CancelTouch();
    }

    public bool OnTouch(View? view, MotionEvent? e)
    {
        if (e is null)
            return true;
        if (e.ActionMasked == MotionEventActions.Down)
            view?.RequestFocus();
        if (_session is not { } session)
            return true;

        int actionIndex = e.ActionIndex;
        if (e.ActionMasked == MotionEventActions.Down)
            CancelTouch();
        // Route each pointer separately so a held gameplay touch can coexist with
        // another finger operating a menu or transport control.
        if (e.ActionMasked is MotionEventActions.Down or MotionEventActions.PointerDown)
        {
            if (_app.TryManualTouchDown(e.GetPointerId(actionIndex), e.GetX(actionIndex), e.GetY(actionIndex)))
            {
                _manualTouchPointers.Add(e.GetPointerId(actionIndex));
                return true;
            }
        }
        if (e.ActionMasked is MotionEventActions.Up or MotionEventActions.PointerUp &&
            _manualTouchPointers.Remove(e.GetPointerId(actionIndex)))
        {
            _app.ManualTouchUp(e.GetPointerId(actionIndex));
            if (e.ActionMasked == MotionEventActions.Up) CancelTouch();
            return true;
        }
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown when _manualTouchPointers.Count > 0 && _pointer == -1:
                _pointer = e.GetPointerId(actionIndex);
                _touchX = e.GetX(actionIndex);
                _touchY = e.GetY(actionIndex);
                _longPressStart = Stopwatch.GetTimestamp();
                Touch(actionIndex, true);
                break;
            case MotionEventActions.PointerDown when _manualTouchPointers.Count == 0 && e.PointerCount >= 2:
                BeginPinch(e, session);
                break;
            case MotionEventActions.Move:
                if (_manualTouchPointers.Count == 0 && (_pinching || e.PointerCount >= 2))
                {
                    UpdatePinch(e, session);
                    break;
                }
                int index = _pointer == -1 ? -1 : e.FindPointerIndex(_pointer);
                if (index >= 0)
                {
                    if (Math.Abs(e.GetX(index) - _touchX) > _touchSlop || Math.Abs(e.GetY(index) - _touchY) > _touchSlop)
                        _longPressStart = 0;
                    Touch(index, null);
                }
                break;
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
                if (_pinching)
                {
                    if (e.PointerCount <= 2)
                    {
                        _pinching = false;
                        _pinchDistance = 0;
                        _pointer = -1;
                        session.CancelTouch();
                    }
                    else
                    {
                        _pinchDistance = PinchDistance(e);
                    }
                    break;
                }
                if (e.GetPointerId(actionIndex) == _pointer)
                {
                    _pointer = -1;
                    _longPressStart = 0;
                    Touch(actionIndex, false);
                }
                break;
            case MotionEventActions.Cancel:
                CancelTouch();
                break;
        }
        return true;

        void BeginPinch(MotionEvent motion, RenderSession renderSession)
        {
            _pointer = -1;
            _longPressStart = 0;
            _pinching = true;
            _pinchDistance = PinchDistance(motion);
            renderSession.CancelTouch();
        }

        void UpdatePinch(MotionEvent motion, RenderSession renderSession)
        {
            if (!_pinching)
            {
                BeginPinch(motion, renderSession);
                return;
            }

            float distance = PinchDistance(motion);
            if (_pinchDistance > 0.5f && distance > 0.5f)
            {
                float scale = distance / _pinchDistance;
                if (MathF.Abs(scale - 1) > 0.0005f)
                {
                    float x = (motion.GetX(0) + motion.GetX(1)) * .5f;
                    float y = (motion.GetY(0) + motion.GetY(1)) * .5f;
                    renderSession.Scroll(x, y, 0, MathF.Log(scale) / .15f);
                }
            }
            _pinchDistance = distance;
        }

        static float PinchDistance(MotionEvent motion)
        {
            if (motion.PointerCount < 2)
                return 0;
            float dx = motion.GetX(0) - motion.GetX(1);
            float dy = motion.GetY(0) - motion.GetY(1);
            return MathF.Sqrt(dx * dx + dy * dy);
        }

        void Touch(int index, bool? down)
        {
            float x = e.GetX(index), y = e.GetY(index);
            session.Touch(x, y, down);
        }
    }

    private void CommitText(string text)
    {
        if (_session is not { } session)
            return;
        foreach (Rune rune in text.EnumerateRunes())
        {
            uint codepoint = (uint)rune.Value;
            session.TextInput(codepoint);
            _app.TextInput(codepoint);
        }
    }

    private void PressImeKey(Keycode code, int count)
    {
        ImGuiKey key = AndroidKeyboard.Map(code);
        if (_session is not { } session || key == ImGuiKey.ImGuiKey_None)
            return;
        for (int i = 0; i < count; i++)
        {
            DispatchEditorKey(session, key, true);
            DispatchEditorKey(session, key, false);
        }
    }

    private void DispatchEditorKey(RenderSession session, ImGuiKey key, bool down)
    {
        if (down && _app.KeyDown(key)) return;
        session.Key(key, down);
        if (!down) _app.KeyUp(key);
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null && e.KeyCode == Keycode.Back && e.Action == KeyEventActions.Down &&
            _app.BackPressed())
            return true;
        if (e is null || _view is not { HasFocus: true } || _session is not { } session ||
            e.IsSystem || e.KeyCode == Keycode.Back ||
            (e.Flags & (KeyEventFlags.SoftKeyboard | KeyEventFlags.VirtualHardKey)) != 0 ||
            e.Action is not (KeyEventActions.Down or KeyEventActions.Up))
            return base.DispatchKeyEvent(e);

        bool down = e.Action == KeyEventActions.Down;
        ImGuiKey key = AndroidKeyboard.Map(e.KeyCode);
        uint codepoint = down ? AndroidKeyboard.TextCodepoint(e) : 0;
        if (key == ImGuiKey.ImGuiKey_None && codepoint == 0)
            return base.DispatchKeyEvent(e);

        session.KeyModifiers(e.IsCtrlPressed, e.IsShiftPressed, e.IsAltPressed, e.IsMetaPressed);
        if (key != ImGuiKey.ImGuiKey_None &&
            (down ? e.RepeatCount == 0 && _pressedKeys.Add(key) : _pressedKeys.Remove(key)))
            DispatchEditorKey(session, key, down);
        if (codepoint != 0)
            // A physical key already went to gameplay through KeyDown. Its character is for text fields only.
            session.TextInput(codepoint);
        return true;
    }

    public bool OnGenericMotion(View? view, MotionEvent? e)
    {
        if (view != _view || _session is not { } session || e is null ||
            e.ActionMasked != MotionEventActions.Scroll || (e.Source & InputSourceType.ClassPointer) == 0)
            return false;

        float x = e.GetAxisValue(Axis.Hscroll), y = e.GetAxisValue(Axis.Vscroll);
        if (x == 0 && y == 0)
            return false;
        session.Scroll(e.GetX(), e.GetY(), x, y);
        _app.Scroll(x, y);
        return true;
    }
}
