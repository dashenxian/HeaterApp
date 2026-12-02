using HeaterApp.Services;
using Microsoft.Extensions.Logging;

namespace HeaterApp;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        // 全局崩溃兜底（2026-12-02 闪退修复）：未处理异常写 crash.log（CacheDirectory，
        // 不需要额外存储权限），下次启动时 MainPage 会把日志显示出来。
        CrashLog.InstallHandlers();

        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if DEBUG
        builder.Logging.AddDebug();
#endif

        // 取暖器 BLE 服务（单例）：扫描 / 自动连接 / 读写 FFB1 / 订阅 FFB2。
        builder.Services.AddSingleton<BleHeaterService>();

        return builder.Build();
    }
}
