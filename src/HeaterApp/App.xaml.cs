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
}
