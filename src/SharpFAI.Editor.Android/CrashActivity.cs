using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace SharpFAI.Editor.Android;

[Activity(
    Name = "cn.starray.sharpfai.CrashActivity",
    Exported = false,
    Theme = "@style/SharpFaiTheme",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
public sealed class CrashActivity : Activity
{
    internal const string ReportPathExtra = "report_path";
    private const string EmptyReport = "没有可用的崩溃报告。";
    private string report = EmptyReport;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        report = ReadReport(Intent?.GetStringExtra(ReportPathExtra));
        SetContentView(BuildContent());
    }

    public override void OnBackPressed() => ExitApplication();

    private View BuildContent()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(24), Dp(20), Dp(24), Dp(16));
        root.SetBackgroundColor(Color.ParseColor("#080d12"));

        var title = new TextView(this)
        {
            Text = "SharpFAI Editor 已崩溃",
            TextSize = 24,
        };
        title.SetTextColor(Color.ParseColor("#f2f5f8"));
        root.AddView(title, MatchWidth());

        var message = new TextView(this)
        {
            Text = "发生了未处理的异常。以下堆栈已保存，可复制后反馈。",
            TextSize = 15,
        };
        message.SetTextColor(Color.ParseColor("#aebdca"));
        message.SetPadding(0, Dp(8), 0, Dp(12));
        root.AddView(message, MatchWidth());

        var reportView = new TextView(this)
        {
            Text = report,
            TextSize = 12,
            Typeface = Typeface.Monospace,
        };
        reportView.SetTextColor(Color.ParseColor("#dbe5ee"));
        reportView.SetTextIsSelectable(true);
        reportView.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        reportView.SetBackgroundColor(Color.ParseColor("#101923"));

        var scroll = new ScrollView(this);
        scroll.AddView(reportView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, 0, 1f) { TopMargin = Dp(4), BottomMargin = Dp(12) });

        var actions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var copy = new Button(this) { Text = "复制堆栈" };
        copy.Click += (_, _) => CopyReport();
        actions.AddView(copy, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var close = new Button(this) { Text = "关闭" };
        close.Click += (_, _) => ExitApplication();
        actions.AddView(close, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        root.AddView(actions, MatchWidth());

        return root;
    }

    private void CopyReport()
    {
        var clipboard = GetSystemService(Context.ClipboardService) as global::Android.Content.ClipboardManager;
        if (clipboard is null)
        {
            Toast.MakeText(this, "无法访问剪贴板。", ToastLength.Long)?.Show();
            return;
        }

        clipboard.PrimaryClip = ClipData.NewPlainText("SharpFAI crash report", report);
        Toast.MakeText(this, "崩溃堆栈已复制。", ToastLength.Short)?.Show();
    }

    private void ExitApplication()
    {
        FinishAffinity();
        FinishAndRemoveTask();
    }

    private static string ReadReport(string? path)
    {
        try
        {
            return path is not null && File.Exists(path) ? File.ReadAllText(path) : EmptyReport;
        }
        catch (Exception error)
        {
            return $"{EmptyReport}\n{error}";
        }
    }

    private LinearLayout.LayoutParams MatchWidth() =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);

    private int Dp(int value) =>
        (int)Math.Round(value * (Resources?.DisplayMetrics?.Density ?? 1f));
}
