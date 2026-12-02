using Android.App;
using Android.Runtime;
using HeaterApp.Services;

namespace HeaterApp;

[Application]
public class MainApplication : MauiApplication
{
    public MainApplication(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
        // Android 原生未处理异常兜底：写 crash.log，下次启动时 MainPage 会显示它。
        // CrashLog.InstallHandlers() 是幂等的，MauiProgram 里也会调一次。
        try
        {
            AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
                CrashLog.Write(e.Exception, "AndroidEnvironment.UnhandledExceptionRaiser");
        }
        catch { /* 兜底本身不能崩 */ }
        CrashLog.InstallHandlers();
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
