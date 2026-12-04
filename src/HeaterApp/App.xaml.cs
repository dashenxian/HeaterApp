using HeaterApp.Services;

namespace HeaterApp;

public partial class App : Application
{
    private readonly BleHeaterService _ble;

    public App(BleHeaterService ble)
    {
        // 全局崩溃兜底（幂等，多处调用也不会重复订阅）。
        HeaterApp.Services.CrashLog.InstallHandlers();
        InitializeComponent();
        _ble = ble;
    }

    // 不在构造里设 MainPage（该属性在 .NET 10 已废弃，CS0618），改走 CreateWindow。
    protected override Window CreateWindow(IActivationState? activationState)
    {
        return new Window(new MainPage(_ble));
    }

    /// <summary>
    /// 回到前台（2026-12-03 后台返回修复）：之前这里什么都没有，切后台再回来
    /// 没有任何逻辑重连/问状态。连着就立即发一次 all 刷新状态，没连着就立刻重扫重连。
    /// </summary>
    protected override void OnResume()
    {
        _ = _ble.OnAppForegroundedAsync();
    }

    /// <summary>切到后台：停掉 30 秒定时刷新（回来再启动）；自动重连循环不停。</summary>
    protected override void OnSleep()
    {
        _ble.OnAppBackgrounded();
    }
}
