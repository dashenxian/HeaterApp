using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Heater.Core;
using HeaterApp.Services;

namespace HeaterApp;

/// <summary>
/// 主界面：复刻小程序（电源 / 温度 / 档位 / 功能 / 模式 / 童锁 / 语音 / 定时），
/// 加调试区（收发帧原文 + 日志）和两个测试开关（测试模式、固定序号 01）。
/// 界面状态由 FFB2 状态帧同步；点按钮就发一条 7 字节控制帧并记日志。
/// </summary>
public partial class MainPage : ContentPage
{
    private readonly BleHeaterService _ble;
    private readonly ObservableCollection<string> _logs = new();
    private readonly ObservableCollection<DiscoveredDevice> _devices = new();

    private bool _started;
    private bool _uiReady; // 界面初始化完成标志：XAML 加载期间触发的事件一律直接返回
    private bool _syncingUi; // 以编程方式改控件时不触发发送
    private bool _powerOn;
    private bool _shakeOn;
    private bool _screenOn = true;
    private int _timerHours;
    private HeaterLevel _level = HeaterLevel.Auto;

    public MainPage(BleHeaterService ble)
    {
        // 根因修复（2026-12-02 闪退）：_ble 必须在 InitializeComponent() 之前赋值。
        // 之前是先 InitializeComponent()、后 _ble = ble，而 XAML 里 AutoConnectSwitch /
        // TestModeSwitch 写了 IsToggled="True"，加载时就会触发 Toggled，处理函数里
        // _ble.SetAutoConnect / ApplyPowerState 访问的 _ble 还是 null → NullReferenceException。
        // 三重防护：(1) 先赋值 _ble 再加载 XAML；(2) XAML 里去掉 IsToggled 初始值，
        // 改在构造完成后的代码里设置；(3) 所有事件处理函数在 _uiReady 之前直接返回。
        _ble = ble;
        _uiReady = false;
        InitializeComponent();

        // 构造完成后再设开关初始值（此时控件都已加载完，_ble 也不为 null；
        // 处理函数因 _uiReady 仍为 false 会直接返回，不会提前发命令）。
        AutoConnectSwitch.IsToggled = true;
        TestModeSwitch.IsToggled = true;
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
    }

    /// <summary>上次启动如有崩溃，crash.log 存在就把内容显示在日志区顶部，方便用户复制发回。</summary>
    private void ShowPreviousCrashLog()
    {
        string? crash;
        try { crash = CrashLog.ReadIfExists(); } catch { return; }
        if (string.IsNullOrEmpty(crash))
            return;
        AddLog("⚠ 上次启动留下了崩溃日志（crash.log），内容如下，复制发回可定位问题：");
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
            return;
        _started = true;
        // 权限申请必须在主线程、且在页面显示出来之后再弹，不要在后台自动连接循环里弹。
        // OnAppearing 本身就在主线程上；先申请，拿到结果再启动自动连接循环。
        try { await _ble.EnsurePermissionsAsync(); }
        catch (Exception ex) { AddLog($"权限申请异常（可继续用手动扫描重试）：{ex.Message}"); }
        try { _ble.Start(); }
        catch (Exception ex) { AddLog($"蓝牙服务启动失败（可点“扫描”重试）：{ex.Message}"); }
    }

    // ---------------- 日志 / UI 同步 ----------------

    private void AddLog(string message)
    {
        try
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    _logs.Add(message);
                    while (_logs.Count > 200)
                        _logs.RemoveAt(0);
                }
                catch { /* 日志区本身不能让 App 崩 */ }
            });
        }
        catch { /* 日志本身不能让 App 崩 */ }
    }

    private void UpdateConnectionUi()
    {
        if (!_uiReady)
            return;
        StatusLabel.Text = _ble.IsConnected
            ? $"已连接：{_ble.ConnectedDeviceName}"
            : "未连接（自动扫描中…）";
        DisconnectButton.IsEnabled = _ble.IsConnected;
        if (!string.IsNullOrEmpty(_ble.LastTxHex))
            LastTxLabel.Text = _ble.LastTxHex;
        if (!string.IsNullOrEmpty(_ble.LastRxHex))
            LastRxLabel.Text = _ble.LastRxHex;
    }

    private void ApplyStatus(HeaterStatus status)
    {
        if (!_uiReady)
            return;
        _syncingUi = true;
        try
        {
            _powerOn = status.Power;
            _shakeOn = status.ShakeHead;
            _screenOn = status.ScreenOn;
            _level = status.Level;
            _timerHours = status.TimerHours;

            PowerButton.Text = $"电源：{(status.Power ? "开" : "关")}";
            TempSlider.Value = Math.Clamp(status.Temperature, HeaterProtocol.MinTemperature, HeaterProtocol.MaxTemperature);
            TempLabel.Text = $"{status.Temperature}°C";
            ShakeButton.Text = $"摆头：{(status.ShakeHead ? "开" : "关")}";
            ScreenButton.Text = $"显示：{(status.ScreenOn ? "亮屏" : "息屏")}";
            ChildLockSwitch.IsToggled = status.ChildLock;
            VoiceSwitch.IsToggled = status.VoiceOn;
            TimerPicker.SelectedIndex = Math.Clamp(status.TimerHours, 0, 24);

            SetSelected(LevelNaturalButton, status.Level == HeaterLevel.Natural);
            SetSelected(LevelOneButton, status.Level == HeaterLevel.One);
            SetSelected(LevelTwoButton, status.Level == HeaterLevel.Two);
            SetSelected(ModeSmartButton, status.Intelligent);
            SetSelected(ModeEcoButton, status.Eco);
            SetSelected(ModeSleepButton, status.Sleep);

            ParsedLabel.Text = status.ToDisplayString();
            if (!string.IsNullOrEmpty(_ble.LastRxHex))
                LastRxLabel.Text = _ble.LastRxHex;
        }
        finally
        {
            _syncingUi = false;
        }
        ApplyPowerState();
    }

    /// <summary>按小程序逻辑：关机时档位/功能/模式置灰；测试模式开时全部可用（方便直接测试）。</summary>
    private void ApplyPowerState()
    {
        if (!_uiReady)
            return;
        var enabled = TestModeSwitch.IsToggled || _powerOn;
        LevelRow.IsEnabled = enabled;
        ShakeButton.IsEnabled = enabled;
        ScreenButton.IsEnabled = enabled;
        ModeRow.IsEnabled = enabled;
        TimerPicker.IsEnabled = enabled;
        TimerButton.IsEnabled = enabled;
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.BackgroundColor = selected ? Colors.Orange : Colors.LightGray;
        button.TextColor = selected ? Colors.White : Colors.Black;
    }

    private async void SendAndRefreshTx(Func<Task<bool>> send)
    {
        await send();
        if (!string.IsNullOrEmpty(_ble.LastTxHex))
            LastTxLabel.Text = _ble.LastTxHex;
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
        var next = !_powerOn;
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

    private void OnLevelNaturalClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(HeaterProtocol.LevelNatural));

    private void OnLevelOneClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(HeaterProtocol.LevelOne));

    private void OnLevelTwoClicked(object? sender, EventArgs e)
        => SendAndRefreshTx(() => _ble.SendLevelAsync(HeaterProtocol.LevelTwo));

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

    private void OnChildLockToggled(object? sender, ToggledEventArgs e)
    {
        if (!_uiReady || _syncingUi)
            return;
        SendAndRefreshTx(() => _ble.SendChildLockAsync(e.Value));
    }

    private void OnVoiceToggled(object? sender, ToggledEventArgs e)
    {
        if (!_uiReady || _syncingUi)
            return;
        SendAndRefreshTx(() => _ble.SendVoiceAsync(e.Value));
    }

    private void OnTimerPickerChanged(object? sender, EventArgs e)
    {
        if (!_uiReady || _syncingUi)
            return;
        _timerHours = TimerPicker.SelectedIndex < 0 ? 0 : TimerPicker.SelectedIndex;
    }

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

    // ---------------- 自定义命令测试 ----------------

    /// <summary>
    /// 自定义命令测试（语音候选命令不用改代码就能试）：命令和数据都按十六进制输，
    /// 数据多个字节用空格分隔。按小程序 controlDevice 的格式组帧并写 FFB1，
    /// 序号走现有的递增序号。输入非法（空、非十六进制、数据超过 8 字节）时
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
            AddLog("自定义命令无效：命令必须是 1~2 位十六进制（如 0B），没发。");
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
        sb.AppendLine($"最近发送（TX）：{_ble.LastTxHex ?? "—"}");
        sb.AppendLine($"最近收到（RX）：{_ble.LastRxHex ?? "—"}");
        sb.AppendLine($"解析后状态：{_ble.LastStatus?.ToDisplayString() ?? ParsedLabel.Text ?? "—"}");
        sb.AppendLine("说明：日志区最多保留 200 行，以下为导出时日志区内的全部内容。");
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
