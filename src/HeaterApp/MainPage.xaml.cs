using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Heater.Core;
using HeaterApp.Services;
using Microsoft.Maui.Storage;

namespace HeaterApp;

/// <summary>
/// 主界面 v1.7（2026-12-03 重做）：
/// 正式界面参照米家 / 华为智慧生活 / Google Home 的排布——顶部设备名 + 连接状态
/// 小药丸、中间大温度数字 + 滑杆/加减、档位/模式分段式圆角胶囊按钮、功能圆角
/// 卡片网格（大字号文字符号 + 名称·状态，不用 emoji 做图标）、突出的大圆形电源按钮；
/// 配色浅暖底 + 暖橙强调色，只用 MAUI 自带控件。
/// 调试区默认隐藏：页眉空白处 3 秒内连点 10 次切换调试模式（仿 Android 开发者模式），
/// 开关用 Preferences 持久化；日志只在调试模式开启时记录。
/// 界面状态由 FFB2 状态帧同步；点按钮就发一条 7 字节控制帧并记日志。
/// </summary>
public partial class MainPage : ContentPage
{
    private readonly BleHeaterService _ble;
    private readonly ObservableCollection<string> _logs = new();
    private readonly ObservableCollection<DiscoveredDevice> _devices = new();

    private bool _started;
    private bool _uiReady; // 界面初始化完成标志：XAML 加载期间触发的事件一律直接返回
    private bool _powerOn;
    private bool _shakeOn;
    private bool _screenOn = true;
    private bool _childLockOn;
    private bool _voiceOn;
    private int _timerHours;
    private HeaterLevel _level = HeaterLevel.Auto;

    // 调试模式（v1.7）：默认关闭，用 Preferences 持久化，重启 App 后保持。
    private const string DebugModeKey = "HeaterDebugMode";
    private bool _debugMode;
    private int _debugTapCount;
    private DateTime _debugTapWindowStart;
    private CancellationTokenSource? _debugHintCts;

    // 配色（v1.7 正式界面：浅暖底 + 暖橙强调色）
    private static readonly Color AccentColor = Color.FromArgb("#F26B1D");
    private static readonly Color PillOffBackground = Color.FromArgb("#F5E9DC");
    private static readonly Color PillOffText = Color.FromArgb("#555555");
    private static readonly Color CardOffStroke = Color.FromArgb("#EFE0D0");
    private static readonly Color CardOnBackground = Color.FromArgb("#FFF1E6");
    private static readonly Color SymbolOffColor = Color.FromArgb("#9A8F86");

    public MainPage(BleHeaterService ble)
    {
        // 根因修复（2026-12-02 闪退）：_ble 必须在 InitializeComponent() 之前赋值。
        // 之前是先 InitializeComponent()、后 _ble = ble，而 XAML 里 AutoConnectSwitch /
        // TestModeSwitch 写了 IsToggled="True"，加载时就会触发 Toggled，处理函数里
        // 访问的 _ble 还是 null → NullReferenceException。
        // 三重防护：(1) 先赋值 _ble 再加载 XAML；(2) XAML 里去掉 IsToggled 初始值，
        // 改在构造完成后的代码里设置；(3) 所有事件处理函数在 _uiReady 之前直接返回。
        _ble = ble;
        _uiReady = false;

        // 先读调试模式开关，再初始化界面；日志门控（AddLog / 服务端 WriteLog）都以它为准，
        // 所以必须在任何 AddLog 之前定下来。
        _debugMode = Preferences.Get(DebugModeKey, false);
        _ble.DebugLoggingEnabled = _debugMode;

        InitializeComponent();

        DebugSection.IsVisible = _debugMode;

        // 构造完成后再设开关初始值（此时控件都已加载完，_ble 也不为 null；
        // 处理函数因 _uiReady 仍为 false 会直接返回，不会提前发命令）。
        AutoConnectSwitch.IsToggled = true;
        TestModeSwitch.IsToggled = true;
        FixedSeqSwitch.IsToggled = false;
        _uiReady = true;

        LogView.ItemsSource = _logs;
        DevicesView.ItemsSource = _devices;

        var timerItems = new List<string> { "取消" };
        for (var h = 1; h <= 24; h++)
            timerItems.Add($"{h} 小时");
        TimerPicker.ItemsSource = timerItems;
        TimerPicker.SelectedIndex = 0;

        _ble.Log += (_, message) => AddLog(message);
        _ble.StatusReceived += (_, status) => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (status is not null)
                ApplyStatus(status);
        });
        _ble.ConnectionChanged += (_, _) => MainThread.BeginInvokeOnMainThread(UpdateConnectionUi);
        _ble.DevicesChanged += (_, devices) => MainThread.BeginInvokeOnMainThread(() =>
        {
            _devices.Clear();
            foreach (var d in devices)
                _devices.Add(d);
        });

        AddLog("HeaterApp 原型已启动。目标设备 UAF028 / 20:23:07:F1:AF:87。");
        AddLog("提示：App 启动后自动扫描，扫到目标设备自动连接；断开后自动重连。");
        ShowPreviousCrashLog();
        UpdateConnectionUi();
        ApplyPowerState();
        // （2026-12-03 后台返回修复）页面重建时服务里如果已有上次的状态，直接恢复显示，
        // 而不是一律显示“未知”：服务是单例，页面重建后还活着，LastStatus 就是上次的状态。
        // 从没收到过状态时才显示“未知”。
        if (_ble.LastStatus is not null)
            ApplyStatus(_ble.LastStatus);
        else
            SetPowerButtonUnknown();
    }

    /// <summary>上次启动如有崩溃，crash.log 存在就把内容显示在日志区顶部，方便用户复制发回。</summary>
    private void ShowPreviousCrashLog()
    {
        string? crash;
        try { crash = CrashLog.ReadIfExists(); } catch { return; }
        if (string.IsNullOrEmpty(crash))
            return;
        AddLog("注意：上次启动留下了崩溃日志（crash.log），内容如下，复制发回可定位问题：");
        foreach (var line in crash.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            if (!string.IsNullOrWhiteSpace(line))
                AddLog(line);
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_started)
        {
            // 回到前台（2026-12-03 后台返回修复）：之前 _started 已是 true 时直接 return，
            // 切后台再回来没有任何逻辑重连/问状态，状态就一直空着。改成每次回到前台
            // 都走一次前台恢复：连着就立即发 all 刷新，没连着就立刻重扫重连。
            _ = _ble.OnAppForegroundedAsync();
            return;
        }
        _started = true;
        // 权限申请必须在主线程、且在页面显示出来之后再弹，不要在后台自动连接循环里弹。
        // OnAppearing 本身就在主线程上；先申请，拿到结果再启动自动连接循环。
        try { await _ble.EnsurePermissionsAsync(); }
        catch (Exception ex) { AddLog($"权限申请异常（可继续用手动扫描重试）：{ex.Message}"); }
        try { _ble.Start(); }
        catch (Exception ex) { AddLog($"蓝牙服务启动失败（可点“扫描”重试）：{ex.Message}"); }
    }

    // ---------------- 调试模式（仿 Android 开发者模式） ----------------

    /// <summary>
    /// 页眉空白处 3 秒内连点 10 次切换调试模式；点到第 10 次之前每次都给倒计时提示
    /// （“再点 X 次开启/关闭调试模式”）。开关持久化，重启 App 后保持。
    /// </summary>
    private void OnHeaderTapped(object? sender, TappedEventArgs e)
    {
        var now = DateTime.UtcNow;
        if (_debugTapCount == 0 || (now - _debugTapWindowStart) > TimeSpan.FromSeconds(3))
        {
            _debugTapCount = 1;
            _debugTapWindowStart = now;
        }
        else
        {
            _debugTapCount++;
        }

        if (_debugTapCount >= 10)
        {
            _debugTapCount = 0;
            SetDebugMode(!_debugMode);
            return;
        }

        var remaining = 10 - _debugTapCount;
        ShowDebugHint(_debugMode
            ? $"再点 {remaining} 次关闭调试模式"
            : $"再点 {remaining} 次开启调试模式");
    }

    private void SetDebugMode(bool enabled)
    {
        _debugMode = enabled;
        try { Preferences.Set(DebugModeKey, enabled); } catch { /* 持久化失败不影响功能 */ }
        _ble.DebugLoggingEnabled = enabled;
        DebugSection.IsVisible = enabled;
        if (!enabled)
        {
            // 关闭调试模式时清空已攒的日志，下次再开从干净的日志开始。
            _logs.Clear();
        }
        ShowDebugHint(enabled ? "已开启调试模式" : "已关闭调试模式");
        AddLog(enabled ? "调试模式已开启：开始记录日志。" : "调试模式已关闭。");
    }

    private void OnExitDebugClicked(object? sender, EventArgs e)
    {
        if (!_uiReady)
            return;
        SetDebugMode(false);
    }

    private void ShowDebugHint(string text)
    {
        DebugHintLabel.Text = text;
        _debugHintCts?.Cancel();
        var cts = new CancellationTokenSource();
        _debugHintCts = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1500, cts.Token); }
            catch (OperationCanceledException) { return; }
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_debugHintCts == cts) DebugHintLabel.Text = string.Empty;
            });
        });
    }

    // ---------------- 日志（只在调试模式开启时记录） ----------------

    /// <summary>
    /// 日志门控（2026-12-03 用户要求）：调试模式没开时这些调用直接跳过，不攒日志；
    /// 服务端的 WriteLog 也有同样的门控。crash.log 是另一条路（全局崩溃处理器，
    /// 崩溃才写一次），不受这个门控影响，一直开着。
    /// </summary>
    private void AddLog(string message)
    {
        if (!_debugMode)
            return;
        try
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    _logs.Insert(0, message);
                    while (_logs.Count > 200)
                        _logs.RemoveAt(_logs.Count - 1);
                }
                catch { /* 日志区本身不能让 App 崩 */ }
            });
        }
        catch { /* 日志本身不能让 App 崩 */ }
    }

    // ---------------- 正式界面：状态同步与样式 ----------------

    /// <summary>还没收到过状态帧时电源不要显示“关”误导人：显示“未知”，等第一条状态帧来了 ApplyStatus 会改成正确的开/关。</summary>
    private void SetPowerButtonUnknown()
    {
        PowerButton.Text = "电源\n未知";
        PowerButton.BackgroundColor = Colors.Transparent;
        PowerButton.TextColor = AccentColor;
        PowerButton.BorderColor = AccentColor;
        PowerButton.BorderWidth = 2;
    }

    private void SetPowerButton(bool on)
    {
        PowerButton.Text = on ? "电源\n开" : "电源\n关";
        PowerButton.BorderWidth = 0;
        if (on)
        {
            PowerButton.BackgroundColor = AccentColor;
            PowerButton.TextColor = Colors.White;
        }
        else
        {
            PowerButton.BackgroundColor = Color.FromArgb("#E8E0D8");
            PowerButton.TextColor = Color.FromArgb("#333333");
        }
    }

    /// <summary>分段胶囊按钮选中态：选中暖橙底 + 白字，未选中暖沙色底 + 深灰字。</summary>
    private static void SetSegmentSelected(Button button, bool selected)
    {
        button.BackgroundColor = selected ? AccentColor : PillOffBackground;
        button.TextColor = selected ? Colors.White : PillOffText;
    }

    /// <summary>功能卡片选中态：开是暖橙浅底 + 暖橙描边 + 暖橙符号，关是白底 + 浅暖描边 + 灰符号；名称后跟“开/关”一眼能区分。</summary>
    private static void SetFunctionCard(Border card, Label symbol, Label name, string nameText, bool on, string? onText = null)
    {
        name.Text = on ? $"{nameText} · {onText ?? "开"}" : $"{nameText} · 关";
        card.BackgroundColor = on ? CardOnBackground : Colors.White;
        card.Stroke = on ? AccentColor : CardOffStroke;
        symbol.TextColor = on ? AccentColor : SymbolOffColor;
    }

    private void UpdateConnectionUi()
    {
        if (!_uiReady)
            return;
        StatusLabel.Text = _ble.IsConnected
            ? $"已连接：{_ble.ConnectedDeviceName}"
            : "未连接（自动扫描中…）";
        ConnDot.Color = _ble.IsConnected ? Colors.Green : Color.FromArgb("#B0A89E");
        DisconnectButton.IsEnabled = _ble.IsConnected;
        // 还没收到过状态帧时电源不要显示“关”误导人：显示“未知”，等第一条状态帧来了
        // ApplyStatus 会改成正确的开/关。断开后标志会重置，下次连上又是“未知”。
        if (!_ble.HasReceivedStatus)
            SetPowerButtonUnknown();
        if (!string.IsNullOrEmpty(_ble.LastTxHex))
            LastTxLabel.Text = _ble.LastTxHex;
        if (!string.IsNullOrEmpty(_ble.LastRxHex))
            LastRxLabel.Text = _ble.LastRxHex;
    }

    private void ApplyStatus(HeaterStatus status)
    {
        if (!_uiReady)
            return;
        _powerOn = status.Power;
        _shakeOn = status.ShakeHead;
        _screenOn = status.ScreenOn;
        _childLockOn = status.ChildLock;
        _voiceOn = status.VoiceOn;
        _level = status.Level;
        _timerHours = status.TimerHours;

        SetPowerButton(status.Power);
        TempSlider.Value = Math.Clamp(status.Temperature, HeaterProtocol.MinTemperature, HeaterProtocol.MaxTemperature);
        TempLabel.Text = $"{status.Temperature}°C";

        SetSegmentSelected(LevelAutoButton, status.Level == HeaterLevel.Auto);
        SetSegmentSelected(LevelOneButton, status.Level == HeaterLevel.One);
        SetSegmentSelected(LevelTwoButton, status.Level == HeaterLevel.Two);
        SetSegmentSelected(LevelNaturalButton, status.Level == HeaterLevel.Natural);
        SetSegmentSelected(ModeSmartButton, status.Intelligent);
        SetSegmentSelected(ModeEcoButton, status.Eco);
        SetSegmentSelected(ModeSleepButton, status.Sleep);

        SetFunctionCard(ShakeCard, ShakeSymbol, ShakeName, "摆头", status.ShakeHead);
        SetFunctionCard(ScreenCard, ScreenSymbol, ScreenName, "显示", status.ScreenOn, "亮屏");
        SetFunctionCard(ChildLockCard, ChildLockSymbol, ChildLockName, "童锁", status.ChildLock);
        SetFunctionCard(VoiceCard, VoiceSymbol, VoiceName, "语音", status.VoiceOn);

        TimerPicker.SelectedIndex = Math.Clamp(status.TimerHours, 0, 24);

        ParsedLabel.Text = status.ToDisplayString();
        if (!string.IsNullOrEmpty(_ble.LastRxHex))
            LastRxLabel.Text = _ble.LastRxHex;
        ApplyPowerState();
    }

    /// <summary>按小程序逻辑：关机时档位/功能/模式置灰；测试模式开时全部可用（方便直接测试）。</summary>
    private void ApplyPowerState()
    {
        if (!_uiReady)
            return;
        var enabled = TestModeSwitch.IsToggled || _powerOn;
        LevelRow.IsEnabled = enabled;
        ModeRow.IsEnabled = enabled;
        FunctionGrid.IsEnabled = enabled;
        TimerPicker.IsEnabled = enabled;
        TimerButton.IsEnabled = enabled;
    }

    private void SendAndRefreshTx(Func<Task<bool>> send)
    {
        _ = Task.Run(async () =>
        {
            await send();
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (!string.IsNullOrEmpty(_ble.LastTxHex))
                    LastTxLabel.Text = _ble.LastTxHex;
            });
        });
    }

    // ---------------- 连接 ----------------

    private void OnAutoConnectToggled(object? sender, ToggledEventArgs e)
    {
        if (!_uiReady)
            return;
        _ble.SetAutoConnect(e.Value);
        AutoConnectHintLabel.Text = e.Value ? "开：扫到 UAF028 自动连" : "关：不自动扫描/重连";
        AddLog(e.Value ? "自动连接开关：开。" : "自动连接开关：关，已停止自动扫描/重连。");
    }

    private async void OnScanClicked(object? sender, EventArgs e)
    {
        ScanButton.IsEnabled = false;
        try { await _ble.ScanOnceAsync(); }
        finally { ScanButton.IsEnabled = true; }
        UpdateConnectionUi();
    }

    private async void OnConnectClicked(object? sender, EventArgs e)
    {
        AddLog("手动连接 UAF028…");
        await _ble.ConnectTargetAsync();
        UpdateConnectionUi();
    }

    private async void OnDisconnectClicked(object? sender, EventArgs e)
    {
        await _ble.DisconnectAsync(manual: true);
        AddLog("手动断开：自动重连已暂停，点“连接”或重开“自动连接”开关可恢复。");
        UpdateConnectionUi();
    }

    private async void OnDeviceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not DiscoveredDevice selected)
            return;
        DevicesView.SelectedItem = null;
        AddLog($"手动连接 {selected.Display}…");
        await _ble.ConnectManualAsync(selected.Device);
        UpdateConnectionUi();
    }

    // ---------------- 控制 ----------------

    private void OnPowerClicked(object? sender, EventArgs e)
    {
        // 还没收到过状态帧时不知道设备现在是开是关，默认按“开机”发；连上后状态会
        // 自动同步一次（all 握手），之后就不会再发错。
        var next = !_ble.HasReceivedStatus ? true : !_powerOn;
        SendAndRefreshTx(() => _ble.SendPowerAsync(next));
    }

    private void OnTempSliderValueChanged(object? sender, ValueChangedEventArgs e)
    {
        if (!_uiReady || TempLabel is null)
            return;
        TempLabel.Text = $"{(int)Math.Round(e.NewValue)}°C";
    }

    private void OnTempSliderDragCompleted(object? sender, EventArgs e)
    {
        var temp = (int)Math.Round(TempSlider.Value);
        SendAndRefreshTx(() => _ble.SendTemperatureAsync(temp));
    }

    private void OnTempSetClicked(object? sender, EventArgs e)
    {
        var temp = (int)Math.Round(TempSlider.Value);
        SendAndRefreshTx(() => _ble.SendTemperatureAsync(temp));
    }

    private void OnTempMinusClicked(object? sender, EventArgs e)
    {
        var temp = Math.Clamp((int)Math.Round(TempSlider.Value) - 1, HeaterProtocol.MinTemperature, HeaterProtocol.MaxTemperature);
        TempSlider.Value = temp;
        SendAndRefreshTx(() => _ble.SendTemperatureAsync(temp));
    }

    private void OnTempPlusClicked(object? sender, EventArgs e)
    {
        var temp = Math.Clamp((int)Math.Round(TempSlider.Value) + 1, HeaterProtocol.MinTemperature, HeaterProtocol.MaxTemperature);
        TempSlider.Value = temp;
        SendAndRefreshTx(() => _ble.SendTemperatureAsync(temp));
    }

    /// <summary>自动档发 00（按状态帧 00=自动的编码）。如果设备不认，状态帧不会变，档位高亮也不会变。</summary>
    private void OnLevelAutoClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(0));

    private void OnLevelOneClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(HeaterProtocol.LevelOne));

    private void OnLevelTwoClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(HeaterProtocol.LevelTwo));

    private void OnLevelNaturalClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(HeaterProtocol.LevelNatural));

    private void OnShakeClicked(object? sender, EventArgs e)
    {
        var next = !_shakeOn;
        SendAndRefreshTx(() => _ble.SendShakeAsync(next));
    }

    private void OnScreenClicked(object? sender, EventArgs e)
    {
        var next = !_screenOn;
        SendAndRefreshTx(() => _ble.SendScreenAsync(next));
    }

    private void OnChildLockClicked(object? sender, EventArgs e)
    {
        _childLockOn = !_childLockOn;
        SendAndRefreshTx(() => _ble.SendChildLockAsync(_childLockOn));
    }

    private void OnVoiceClicked(object? sender, EventArgs e)
    {
        _voiceOn = !_voiceOn;
        SendAndRefreshTx(() => _ble.SendVoiceAsync(_voiceOn));
    }

    private async void OnModeSmartClicked(object? sender, EventArgs e) => await SendModeAsync(intelligent: true);
    private async void OnModeEcoClicked(object? sender, EventArgs e) => await SendModeAsync(eco: true);
    private async void OnModeSleepClicked(object? sender, EventArgs e) => await SendModeAsync(sleep: true);

    /// <summary>三种模式互斥（状态帧里智能/ECO/睡眠各占一位，抓包里每次只开一个）：选中的开，其余两个关。</summary>
    private async Task SendModeAsync(bool intelligent = false, bool eco = false, bool sleep = false)
    {
        await _ble.SendIntelligentAsync(intelligent);
        await _ble.SendEcoAsync(eco);
        await _ble.SendSleepAsync(sleep);
        if (!string.IsNullOrEmpty(_ble.LastTxHex))
            LastTxLabel.Text = _ble.LastTxHex;
    }

    private void OnTimerPickerChanged(object? sender, EventArgs e)
    {
        if (!_uiReady)
            return;
        _timerHours = TimerPicker.SelectedIndex < 0 ? 0 : TimerPicker.SelectedIndex;
    }

    /// <summary>定时只做关机（定时开机不做：取暖器多半不支持，App 端定时要后台运行才能实现）。</summary>
    private void OnTimerClicked(object? sender, EventArgs e)
    {
        SendAndRefreshTx(() => _ble.SendTimingOffAsync(_timerHours));
    }

    private void OnTestModeToggled(object? sender, ToggledEventArgs e)
    {
        if (!_uiReady)
            return;
        AddLog(e.Value ? "测试模式：开，关机状态下也可以发所有命令。" : "测试模式：关，关机时档位/模式等按小程序逻辑置灰。");
        ApplyPowerState();
    }

    private void OnFixedSeqToggled(object? sender, ToggledEventArgs e)
    {
        if (!_uiReady)
            return;
        _ble.FixedSequence = e.Value;
        AddLog(e.Value ? "序号策略：固定序号 01。" : "序号策略：每次发送序号递增（1…255 回绕）。");
    }

    // ---------------- 自定义命令测试 / 查询状态 ----------------

    /// <summary>
    /// 自定义命令测试（语音候选命令不用改代码就能试）：命令和数据都按十六进制输，
    /// 数据多个字节用空格分隔。按小程序 controlDevice 的格式组帧，序号走现有的递增序号。
    /// 写通道看“写 FFB4”开关：默认关 = 写 FFB1；打开后写 FFB4（只影响自定义命令，
    /// 其他按钮永远写 FFB1）。输入非法（空、非十六进制、数据超过 8 字节）时
    /// 只记日志提示，不发、不崩。
    /// </summary>
    private void OnCustomCmdClicked(object? sender, EventArgs e)
    {
        if (!_uiReady)
            return;

        var cmdText = (CustomCmdEntry.Text ?? string.Empty).Trim();
        if (cmdText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            cmdText = cmdText[2..];
        if (cmdText.Length is 0 or > 2 ||
            !byte.TryParse(cmdText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var command))
        {
            AddLog("自定义命令无效：命令必须是 1~2 位十六进制（如 0F），没发。");
            return;
        }

        var dataText = (CustomDataEntry.Text ?? string.Empty).Trim();
        if (dataText.Length == 0)
        {
            AddLog("自定义命令无效：数据不能为空（如 01，多个字节用空格分隔），没发。");
            return;
        }
        var tokens = dataText.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 8)
        {
            AddLog($"自定义命令无效：数据最多 8 字节，你输了 {tokens.Length} 字节，没发。");
            return;
        }
        var data = new byte[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                token = token[2..];
            if (token.Length is 0 or > 2 ||
                !byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out data[i]))
            {
                AddLog($"自定义命令无效：数据第 {i + 1} 个字节“{tokens[i]}”不是十六进制，没发。");
                return;
            }
        }

        SendAndRefreshTx(() => _ble.SendCustomCommandAsync(
            command, data, $"自定义命令 {command:X2} {string.Join(" ", data.Select(b => b.ToString("X2")))}"));
    }

    /// <summary>“写 FFB4”开关：只影响自定义命令测试的写通道（FFB1 还是 FFB4），其他按钮永远写 FFB1。</summary>
    private void OnFfb4Toggled(object? sender, ToggledEventArgs e)
    {
        if (!_uiReady)
            return;
        _ble.WriteCustomViaBackupChannel = e.Value;
        AddLog(e.Value ? "自定义命令写通道：FFB4（备用通道；只影响自定义命令测试）。" : "自定义命令写通道：FFB1（默认）。");
    }

    /// <summary>手动“查询状态”（调试区按钮）：点一下发一次 "all"（00 00），设备应回一条完整 0x53 状态帧。</summary>
    private async void OnQueryStatusClicked(object? sender, EventArgs e)
    {
        if (!_uiReady)
            return;
        await _ble.SendQueryAllAsync();
        if (!string.IsNullOrEmpty(_ble.LastTxHex))
            LastTxLabel.Text = _ble.LastTxHex;
    }

    // ---------------- 日志导出 ----------------

    /// <summary>
    /// 导出日志：把当前状态 + 日志区全部日志行（最多 200 行）+ crash.log（如有）
    /// 写成 UTF-8 文本文件，调起系统分享面板让用户发给开发者。
    /// 写文件或分享失败都只记日志 + 弹窗告知文件路径，绝不闪退。
    /// </summary>
    private async void OnExportLogClicked(object? sender, EventArgs e)
    {
        if (!_uiReady)
            return;

        var fileName = $"heater-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
        string path;
        try
        {
            path = Path.Combine(FileSystem.CacheDirectory, fileName);
        }
        catch (Exception ex)
        {
            AddLog($"导出日志失败：取不到缓存目录（{ex.Message}）。");
            await DisplayAlertAsync("导出日志失败", $"取不到缓存目录：{ex.Message}", "确定");
            return;
        }

        // 先快照日志行（在 UI 线程上读 _logs；写文件在后台不阻塞界面）。
        var logLines = _logs.ToList();

        var sb = new StringBuilder();
        sb.AppendLine("HeaterApp 日志导出");
        sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("App：HeaterApp 原型");
        sb.AppendLine("目标设备：UAF028 / 20:23:07:F1:AF:87");
        sb.AppendLine($"连接状态：{(_ble.IsConnected ? "已连接" : "未连接")}（{_ble.ConnectedDeviceName ?? "无"}）");
        sb.AppendLine($"自动连接：{(_ble.AutoConnect ? "开" : "关")}");
        sb.AppendLine($"固定序号 01：{(_ble.FixedSequence ? "开" : "关")}");
        sb.AppendLine($"测试模式：{(TestModeSwitch.IsToggled ? "开" : "关")}");
        sb.AppendLine($"调试模式：{(_debugMode ? "开" : "关")}");
        sb.AppendLine($"最近发送（TX）：{_ble.LastTxHex ?? "—"}");
        sb.AppendLine($"最近收到（RX）：{_ble.LastRxHex ?? "—"}");
        sb.AppendLine($"解析后状态：{_ble.LastStatus?.ToDisplayString() ?? ParsedLabel.Text ?? "—"}");
        sb.AppendLine("说明：日志只在调试模式开启时记录；以下为导出时日志区内的全部内容（最多 200 行）。");
        sb.AppendLine("---- 日志 ----");
        foreach (var line in logLines)
            sb.AppendLine(line);
        sb.AppendLine("---- 日志结束 ----");

        string? crash = null;
        try { crash = CrashLog.ReadIfExists(); } catch { crash = null; }
        if (!string.IsNullOrEmpty(crash))
        {
            sb.AppendLine();
            sb.AppendLine("---- 崩溃日志 crash.log（全文） ----");
            sb.AppendLine(crash);
            sb.AppendLine("---- 崩溃日志结束 ----");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("崩溃日志 crash.log：无");
        }

        try
        {
            await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            AddLog($"导出日志失败：写文件失败（{ex.Message}）。");
            await DisplayAlertAsync("导出日志失败", $"写文件失败：{ex.Message}", "确定");
            return;
        }

        AddLog($"日志已导出：{fileName}");

        try
        {
            await Share.RequestAsync(new ShareFileRequest
            {
                Title = "HeaterApp 日志",
                File = new ShareFile(path)
            });
        }
        catch (Exception ex)
        {
            AddLog($"分享失败（文件已保存，可手动找出来发）：{path}，原因：{ex.Message}");
            await DisplayAlertAsync("分享未完成",
                $"日志文件已保存到：\n{path}\n\n分享失败原因：{ex.Message}\n\n可以用文件管理到上面这个位置找到 {fileName} 发给我。",
                "确定");
        }
    }
}
