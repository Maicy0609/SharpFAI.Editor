using Android.App;
using Android.Runtime;
using SharpFAI.Editor.Android.Platform;

namespace SharpFAI.Editor.Android;

[Application(Name = "cn.starray.sharpfai.SharpFaiApplication")]
public sealed class SharpFaiApplication : Application
{
    public SharpFaiApplication(nint handle, JniHandleOwnership transfer)
        : base(handle, transfer)
    {
    }

    public override void OnCreate()
    {
        CrashReporter.Install(this);
        base.OnCreate();
    }
}
