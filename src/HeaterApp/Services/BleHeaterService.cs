using System.Text;
using Heater.Core;
using Plugin.BLE;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using Plugin.BLE.Abstractions.EventArgs;

#if ANDROID
using Android.Bluetooth;
#endif

namespace HeaterApp.Services;

/// <summary>扫描到的一个设备（界面列表用）。</summary>
public sealed class DiscoveredDevice
{
    public required IDevice Device { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }
    public int Rssi { get; init; }
    public bool IsTarget { get; init; }
    public bool AdvertisesHeaterService { get; init; }

    public string Display =>
        $"{(string.IsNullOrEmpty(Name) ? "(未知设备)" : Name)}" +
        $"{(string.IsNullOrEmpty(Address) ? "" : $" · {Address}")} · {Rssi} dBm" +
        $"{(IsTarget ? " ★ 目标设备" : "")}" +
        $"{(AdvertisesHeaterService ? " · FFB0" : "")}";
}

/// <summary>
/// 取暖器 BLE 服务：扫描 / 连接 / 读写 FFB1 / 订阅 FFB2。
/// 自动连接：启动后自动扫描，名称等于 UAF028 或地址等于 20:23:07:F1:AF:87
/// 任一命中即自动连接；断开后自动重连（退避重试）；“自动连接”开关默认开，
/// 关掉后停止自动重连；手动断开视为用户主动操作，暂停自动重连，直到下次
/// 手动连接或重新打开开关。
/// </summary>
public sealed class BleHeaterService
{
    // 懒初始化适配器（2026-12-02 闪退修复）：之前是字段初始化器
    // `private readonly IAdapter _adapter = CrossBluetoothLE.Current.Adapter;`，
    // 在 DI 创建单例、Activity 还没就绪时就跑，部分 vivo/OriginOS 机型上可能抛异常
    // 导致 App 一启动就崩。现在只在真正要用时才取，失败只记日志、不向外抛。
    private IAdapter? _adapter;
    private bool _adapterInitLogged;

    /// <summary>取适配器；取不到返回 null（只记一次日志）。调用方必须判空。</summary>
    private IAdapter? Adapter
    {
        get
        {
            if (_adapter is not null)
                return _adapter;
            try
            {
                _adapter = CrossBluetoothLE.Current.Adapter;
            }
            catch (Exception ex)
            {
                if (!_adapterInitLogged)
                {
                    _adapterInitLogged = true;
                    WriteLog($"蓝牙适配器初始化失败：{ex.GetType().Name}：{ex.Message}");
                }
            }
            return _adapter;
        }
    }

    /// <summary>允许下次访问时重试初始化适配器（Start / 手动扫描时调用）。</summary>
    private void RetryAdapterInit() => _adapterInitLogged = false;

    private IDevice? _device;
    private ICharacteristic? _writeChar;  // FFB1
    private ICharacteristic? _notifyChar; // FFB2
    private ICharacteristic? _indicateChar; // FFB5（只观察）
    private ICharacteristic? _backupWriteChar; // FFB4：备用写通道（自定义命令测试区开关可改写到它）

    private readonly List<DiscoveredDevice> _discovered = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    private bool _eventsHooked;
    private bool _loopStarted;
    private bool _connecting;
    private bool _userDisconnected; // 手动断开后暂停自动重连
    private int _reconnectAttempt;
    private byte _sequence; // 0 起始，第一次发送为 1

    /// <summary>是否收到过状态帧（初始读取或 FFB2 通知解析成功即为 true；断开/重连时重置）。</summary>
    private bool _statusReceived;

    /// <summary>
    /// 调试日志门控（2026-12-03 用户要求）：只有调试模式开着才记录滚动日志，
    /// 否则日志会越攒越多。默认关，MainPage 从 Preferences 读调试模式开关后设置。
    /// 关着时 WriteLog 直接跳过；crash.log 是另一条路（全局崩溃处理器，崩溃才写
    /// 一次），不受这个门控影响，一直开着。
    /// </summary>
    public bool DebugLoggingEnabled { get; set; }

    /// <summary>握手任务的取消源（每次连接新建，断开时取消：停掉 all 轮询和 ping 心跳）。</summary>
    private CancellationTokenSource? _handshakeCts;

    /// <summary>App 是否在前台（2026-12-03 后台返回修复）：30 秒定时刷新只在前台跑；切后台停掉，回来再启动。</summary>
    private bool _isForeground = true;

    /// <summary>定时刷新任务的取消源（每次启动新建，断开/切后台时取消）。</summary>
    private CancellationTokenSource? _refreshCts;

    /// <summary>自动重连退避等待的取消源：回到前台时取消它，循环立刻重扫，而不是等满 30 秒退避。</summary>
    private CancellationTokenSource? _backoffCts;

    /// <summary>上次前台恢复时发 all 的时间：OnResume 和 OnAppearing 可能连着触发，2 秒内只发一次。</summary>
    private DateTime _lastForegroundRefreshUtc = DateTime.MinValue;

    /// <summary>
    /// 定时刷新间隔（2026-12-03）：连着且在前台且已收到过状态时，每 30 秒发一次 all（00 00）刷新状态。
    /// 30 秒是折中值：all 只是一条 7 字节写 + 一条 17 字节回包，耗电可忽略；再密没必要，再稀则状态刷新慢。
    /// </summary>
    public static readonly TimeSpan PeriodicRefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 自定义命令测试区开关：写 FFB4（备用通道）。默认关 = 自定义命令写 FFB1（和现在一样）；
    /// 打开后自定义命令改写到已发现的 FFB4 特征。只影响自定义命令，其他所有按钮
    /// （电源/温度/档位/语音等）一律继续写 FFB1。
    /// </summary>
    public bool WriteCustomViaBackupChannel { get; set; }

    /// <summary>
    /// 权限申请防护（2026-12-02 定位弹窗修复）：每种权限每个 App 启动会话里
    /// 最多申请一次。之前 EnsurePermissionsAsync 在每次扫描/自动连接循环里都调
    /// RequestAsync，定位一旦被拒绝（或用户只给了“仅这一次”）就会每次打开 App 都弹，
    /// 很烦。被拒绝过的这次启动内不再反复弹，只记日志提醒去系统设置里开。
    /// </summary>
    private bool _bluetoothPermissionRequested;
    private bool _locationPermissionRequested;
    private bool _locationSkipLogged;

    /// <summary>最近一次服务发现看到的服务 UUID 列表（定位“未找到 FFB0”用）。</summary>
    private List<string> _lastDiscoveredServiceIds = new();

    /// <summary>自动连接开关，默认开。</summary>
    public bool AutoConnect { get; private set; } = true;

    /// <summary>调试开关：固定序号 01（默认关 = 每次发送序号递增，255 后回绕到 1）。</summary>
    public bool FixedSequence { get; set; }

    public bool IsConnected { get; private set; }
    public bool IsScanning => Adapter?.IsScanning ?? false;
    public string? ConnectedDeviceName { get; private set; }
    public string? LastTxHex { get; private set; }
    public string? LastRxHex { get; private set; }
    public HeaterStatus? LastStatus { get; private set; }

    /// <summary>是否收到过设备状态帧（初始读取或 FFB2 通知解析成功即为 true；断开后重置）。</summary>
    public bool HasReceivedStatus => _statusReceived;

    public event EventHandler<string>? Log;
    public event EventHandler<HeaterStatus?>? StatusReceived;
    public event EventHandler? ConnectionChanged;
    public event EventHandler<IReadOnlyList<DiscoveredDevice>>? DevicesChanged;

    public IReadOnlyList<DiscoveredDevice> DiscoveredDevices
    {
        get { lock (_lock) { return _discovered.ToList(); } }
    }

    private void WriteLog(string message)
    {
        // 日志门控（2026-12-03 用户要求）：调试模式没开就不记滚动日志，避免
        // 正常使用时日志越攒越多。crash.log 不走这里，不受影响。
        if (!DebugLoggingEnabled)
            return;
        Log?.Invoke(this, $"{DateTime.Now:HH:mm:ss} {message}");
    }

    // ---------------- 启动 / 自动连接 ----------------

    /// <summary>App 启动时调用一次：挂事件、启动自动连接循环。适配器取不到时只记日志、不崩。</summary>
    public void Start()
    {
        if (_eventsHooked)
            return;

        RetryAdapterInit();
        var adapter = Adapter;
        if (adapter is null)
        {
            WriteLog("蓝牙适配器不可用，自动连接未启动；请确认蓝牙已开，点“扫描”可重试。");
            return;
        }
        _eventsHooked = true;

        adapter.DeviceDiscovered += OnDeviceDiscovered;
        adapter.DeviceConnected += OnDeviceConnected;
        adapter.DeviceDisconnected += OnDeviceDisconnected;
        adapter.DeviceConnectionLost += OnDeviceConnectionLost;

        WriteLog($"自动连接已开启：目标 {HeaterProtocol.TargetDeviceName} / {HeaterProtocol.TargetDeviceAddress}，启动后自动扫描。");
        StartAutoConnectLoop();
    }

    /// <summary>“自动连接”开关：打开 = 恢复自动扫描/重连；关闭 = 停止自动扫描/重连。</summary>
    public void SetAutoConnect(bool enabled)
    {
        AutoConnect = enabled;
        if (enabled)
        {
            _userDisconnected = false;
            _reconnectAttempt = 0;
            WriteLog("自动连接已打开，开始扫描目标设备。");
            StartAutoConnectLoop();
        }
        else
        {
            WriteLog("自动连接已关闭，停止自动扫描/重连（已连接的设备不受影响）。");
            _ = StopScanningAsync();
        }
    }

    private void StartAutoConnectLoop()
    {
        if (_loopStarted)
            return;
        _loopStarted = true;
        _ = AutoConnectLoopAsync();
    }

    /// <summary>可被前台恢复打断的退避等待：回到前台时取消它，循环立刻重扫，而不是等满退避时间。</summary>
    private async Task DelayBackoffAsync(TimeSpan delay)
    {
        var cts = new CancellationTokenSource();
        _backoffCts = cts;
        try
        {
            await Task.Delay(delay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            WriteLog("前台恢复：退避等待被打断，立即重新扫描。");
        }
        finally
        {
            if (_backoffCts == cts)
                _backoffCts = null;
        }
    }

    /// <summary>打断正在进行的退避等待（回到前台时调用），让自动连接循环立刻重扫。</summary>
    private void CancelBackoffDelay()
    {
        try { _backoffCts?.Cancel(); } catch { /* 已释放/已取消 */ }
        _backoffCts = null;
    }

    private async Task AutoConnectLoopAsync()
    {
        while (true)
        {
            try
            {
                if (AutoConnect && !_userDisconnected && !IsConnected && !_connecting)
                {
                    var target = await ScanForTargetAsync(TimeSpan.FromSeconds(8));
                    if (target is not null && AutoConnect && !_userDisconnected && !IsConnected)
                    {
                        await ConnectAsync(target);
                    }

                    if (!IsConnected)
                    {
                        // 退避重试：2s、4s、8s、16s、30s（封顶 30s）
                        _reconnectAttempt++;
                        var delaySeconds = Math.Min(1 << Math.Min(_reconnectAttempt, 4), 30);
                        WriteLog($"未找到目标设备，{delaySeconds} 秒后重试（第 {_reconnectAttempt} 次）。");
                        await DelayBackoffAsync(TimeSpan.FromSeconds(delaySeconds));
                    }
                    else
                    {
                        _reconnectAttempt = 0;
                    }
                }
                else
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
            catch (Exception ex)
            {
                WriteLog($"自动连接循环异常：{ex.GetType().Name}：{ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }
    }

    // ---------------- 扫描 ----------------

    /// <summary>手动扫描一次（8 秒），结果进设备列表；扫到目标设备时自动连接逻辑同样生效。</summary>
    public async Task ScanOnceAsync()
    {
        if (!await EnsurePermissionsAsync())
            return;
        _discovered.Clear();
        DevicesChanged?.Invoke(this, DiscoveredDevices);
        await ScanInternalAsync(TimeSpan.FromSeconds(8));
        WriteLog($"扫描结束，共发现 {_discovered.Count} 台设备。");
    }

    private async Task<IDevice?> ScanForTargetAsync(TimeSpan duration)
    {
        if (!await EnsurePermissionsAsync())
            return null;
        var target = await ScanInternalAsync(duration);
        return target;
    }

    /// <summary>
    /// 扫描：不过滤服务 UUID（不要只靠 FFB0 过滤），在发现回调里按名称/地址匹配目标。
    /// 返回扫描期间命中的目标设备（没有则 null）。
    /// </summary>
    private async Task<IDevice?> ScanInternalAsync(TimeSpan duration)
    {
        bool bluetoothOn;
        try
        {
            bluetoothOn = CrossBluetoothLE.Current.State == BluetoothState.On;
        }
        catch (Exception ex)
        {
            WriteLog($"蓝牙状态检查失败：{ex.Message}");
            return null;
        }
        if (!bluetoothOn)
        {
            WriteLog("蓝牙未开启，请先打开手机蓝牙。");
            return null;
        }

        RetryAdapterInit();
        var adapter = Adapter;
        if (adapter is null)
        {
            WriteLog("蓝牙适配器不可用，无法扫描。");
            return null;
        }

        IDevice? target = null;
        var found = new TaskCompletionSource<IDevice?>();
        EventHandler<DeviceEventArgs>? handler = (_, e) =>
        {
            var info = ToDiscoveredDevice(e.Device);
            if (info.IsTarget && target is null)
            {
                target = e.Device;
                found.TrySetResult(e.Device);
            }
        };

        try
        {
            adapter.DeviceDiscovered += handler;
            WriteLog("开始扫描蓝牙设备…");
            await adapter.StartScanningForDevicesAsync();
            var completed = await Task.WhenAny(found.Task, Task.Delay(duration));
            if (completed == found.Task)
                WriteLog("扫描中发现目标设备。");
        }
        catch (Exception ex)
        {
            WriteLog($"扫描失败：{ex.Message}");
        }
        finally
        {
            try { adapter.DeviceDiscovered -= handler; } catch { /* 忽略 */ }
            await StopScanningAsync();
        }
        return target;
    }

    private async Task StopScanningAsync()
    {
        try
        {
            var adapter = Adapter;
            if (adapter is not null && adapter.IsScanning)
                await adapter.StopScanningForDevicesAsync();
        }
        catch (Exception ex)
        {
            WriteLog($"停止扫描失败：{ex.Message}");
        }
    }

    private void OnDeviceDiscovered(object? sender, DeviceEventArgs e)
    {
        var info = ToDiscoveredDevice(e.Device);
        lock (_lock)
        {
            var index = _discovered.FindIndex(d => d.Device.Id == e.Device.Id);
            if (index >= 0)
                _discovered[index] = info;
            else
                _discovered.Add(info);
        }
        DevicesChanged?.Invoke(this, DiscoveredDevices);

        // 注意（2026-12-02 连上马上断开修复）：这里只负责更新设备列表，不再发起连接。
        // 之前这里、ScanInternalAsync 的 handler、AutoConnectLoop 三处都在调 ConnectAsync，
        // 同一次扫描会并发连同一个设备。自动连接只走一条路：ScanInternalAsync 的 handler
        // 把目标设备返回给 AutoConnectLoop，由循环里统一调 ConnectAsync。
    }

    // ---------------- 连接 ----------------

    /// <summary>手动连接指定设备（设备列表点选 / “连接”按钮）：清除手动断开标记。</summary>
    public async Task ConnectManualAsync(IDevice device)
    {
        _userDisconnected = false;
        _reconnectAttempt = 0;
        await ConnectAsync(device);
    }

    /// <summary>连接目标设备（按名称/地址在已发现列表里找，找不到就先扫一轮）。</summary>
    public async Task ConnectTargetAsync()
    {
        var target = DiscoveredDevices.FirstOrDefault(d => d.IsTarget);
        if (target is not null)
        {
            await ConnectManualAsync(target.Device);
            return;
        }
        WriteLog("列表里还没有目标设备，先扫描 8 秒…");
        var found = await ScanForTargetAsync(TimeSpan.FromSeconds(8));
        if (found is not null)
            await ConnectManualAsync(found);
        else
            WriteLog("没有扫到 UAF028：请确认取暖器已开机、在蓝牙范围内，手机蓝牙已开（Android 12+ 不再需要定位权限）。");
    }

    public async Task ConnectAsync(IDevice device)
    {
        // 修复（2026-12-02）：之前 WaitAsync() 后从未 Release()，第一次连接后信号量
        // 永远为 0，第二次连接会在 WaitAsync 上一直等。现保证拿到锁就一定释放，
        // 且 ConnectAsync 本身保证不向外抛异常（fire-and-forget 调用方安全）。
        var lockTaken = false;
        try
        {
            await _connectLock.WaitAsync();
            lockTaken = true;
            await ConnectInnerAsync(device);
        }
        catch (Exception ex)
        {
            WriteLog($"连接失败：{ex.GetType().Name}：{ex.Message}");
            IsConnected = false;
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _connecting = false;
            if (lockTaken)
                _connectLock.Release();
        }
    }

    private async Task ConnectInnerAsync(IDevice device)
    {
        try
        {
            if (IsConnected && _device?.Id == device.Id)
                return;
            if (_connecting)
                return;
            _connecting = true;

            var adapter = Adapter;
            if (adapter is null)
            {
                WriteLog("蓝牙适配器不可用，无法连接。");
                return;
            }

            await StopScanningAsync();
            WriteLog($"正在连接 {device.Name}…");
            await adapter.ConnectToDeviceAsync(device, new ConnectParameters(autoConnect: false, forceBleTransport: true));
            _device = device;
            ConnectedDeviceName = string.IsNullOrEmpty(device.Name) ? device.Id.ToString() : device.Name;
            IsConnected = true;
            _statusReceived = false; // 新连接：上次的状态已过期，等这次的状态帧来了再置 true
            _reconnectAttempt = 0;
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
            WriteLog($"已连接：{ConnectedDeviceName}，正在发现服务…");

            // 服务发现带重试（2026-12-02 连上马上断开修复）：日志证明链路能连上，
            // 但 GetServiceAsync(FFB0) 一次就返回 null 或发现过程中连接就丢了，
            // 而 nRF 同一台手机能看到 FFB0。便宜蓝牙芯片服务发现可能很慢，
            // 不要一次判死刑。每次用 GetServicesAsync() 拿全部服务并记下数量和 UUID：
            // 列表为空 = 发现根本没回来；有别的服务唯独没有 FFB0 = UUID 匹配问题；
            // 每次都抛异常 = 发现过程被打断。
            IService? service = null;
            var lastDiscoveryError = string.Empty;
            var discoveryAttempt = 0;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                discoveryAttempt = attempt;
                try
                {
                    var services = await device.GetServicesAsync();
                    var list = services?.ToList() ?? new List<IService>();
                    _lastDiscoveredServiceIds = list.Select(s => s.Id.ToString()).ToList();
                    WriteLog($"发现到的服务（第 {attempt}/3 次）：共 {list.Count} 个：{(_lastDiscoveredServiceIds.Count == 0 ? "（空）" : string.Join(", ", _lastDiscoveredServiceIds))}");
                    service = list.FirstOrDefault(s => HeaterProtocol.MatchesShortUuid(s.Id, HeaterProtocol.ServiceShortUuid));
                    if (service is not null)
                        break;
                    WriteLog($"第 {attempt}/3 次发现服务：列表里没有 FFB0。");
                }
                catch (Exception ex)
                {
                    lastDiscoveryError = $"{ex.GetType().Name}：{ex.Message}";
                    WriteLog($"第 {attempt}/3 次发现服务失败：{lastDiscoveryError}");
                }

                if (service is null && attempt < 3)
                    await Task.Delay(TimeSpan.FromMilliseconds(800));
            }

            if (service is null)
            {
                WriteLog($"3 次发现服务都失败，未找到服务 FFB0，断开连接。最后一次发现到的服务（共 {_lastDiscoveredServiceIds.Count} 个）：{(_lastDiscoveredServiceIds.Count == 0 ? "（空）" : string.Join(", ", _lastDiscoveredServiceIds))}。{(string.IsNullOrEmpty(lastDiscoveryError) ? "" : "最后一次错误：" + lastDiscoveryError)}");
                await DisconnectAsync(manual: false);
                return;
            }
            WriteLog($"已发现服务 FFB0（第 {discoveryAttempt} 次尝试）。");

            // 特征也按短 UUID 宽容匹配（和服务一样，设备特征用的是 9B 基 UUID）：
            // 先拿全部特征再按短 UUID 挑，避免只拿完整 Guid 比对又被基 UUID 那一位坑到。
            var characteristics = (await service.GetCharacteristicsAsync())?.ToList() ?? new List<ICharacteristic>();
            WriteLog($"发现到的特征：共 {characteristics.Count} 个：{(characteristics.Count == 0 ? "（空）" : string.Join(", ", characteristics.Select(c => c.Id.ToString())))}");
            _writeChar = characteristics.FirstOrDefault(c => HeaterProtocol.MatchesShortUuid(c.Id, HeaterProtocol.WriteShortUuid));
            _notifyChar = characteristics.FirstOrDefault(c => HeaterProtocol.MatchesShortUuid(c.Id, HeaterProtocol.NotifyShortUuid));
            if (_writeChar is null || _notifyChar is null)
            {
                WriteLog($"特征缺失：FFB1={(_writeChar is null ? "无" : "有")}，FFB2={(_notifyChar is null ? "无" : "有")}，断开连接。");
                await DisconnectAsync(manual: false);
                return;
            }

            // FFB4 备用写通道：存起来，自定义命令测试区“写 FFB4”开关打开时写它；
            // 其他按钮一律继续写 FFB1。
            var backup = characteristics.FirstOrDefault(c => HeaterProtocol.MatchesShortUuid(c.Id, HeaterProtocol.BackupWriteShortUuid));
            _backupWriteChar = backup;
            WriteLog(backup is null ? "FFB4 备用写通道：未发现。" : "FFB4 备用写通道：已发现，自定义命令测试区开“写 FFB4”开关可改写到它。");

            // FFB2：先订阅通知，再读当前状态（2026-12-02 状态同步修复）。
            // 之前是先读后订阅，但日志证实 ReadAsync 回来的就是空数据（既没有
            // “FFB2 初始读取”那行，也没有读取失败那行），而且设备只在状态真正变化时
            // 才发通知，所以连上后 App 一直不知道设备状态：电源按钮默认显示“关”，
            // 用户连点 13 次电源发的全是“电源开”空操作，直到改温度才回第一条状态帧。
            // 改成先订阅、再读 3 次（每次间隔 500ms），每次读取的结果都记到日志里，
            // 下次日志能看出来读取到底回不回数据。
            _notifyChar.ValueUpdated += OnNotifyValueUpdated;
            await _notifyChar.StartUpdatesAsync();
            WriteLog("已订阅 FFB2 状态通知。");

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var (initial, _) = await _notifyChar.ReadAsync();
                    if (initial is { Length: > 0 })
                    {
                        HandleStatusBytes(initial, $"FFB2 初始读取（第 {attempt}/3 次）");
                        if (_statusReceived)
                            break;
                    }
                    else
                    {
                        WriteLog($"FFB2 初始读取（第 {attempt}/3 次）：读到空数据。");
                    }
                }
                catch (Exception ex)
                {
                    WriteLog($"FFB2 初始读取（第 {attempt}/3 次）失败：{ex.GetType().Name}：{ex.Message}");
                }

                if (attempt < 3)
                    await Task.Delay(TimeSpan.FromMilliseconds(500));
            }

            if (!_statusReceived)
                WriteLog("FFB2 初始读取为空，暂未收到设备状态通知；电源显示“未知”。正在每 2 秒自动发查询状态（all，00 00），收到第一条状态帧就停。");

            // 连上自动握手（2026-12-03，按小程序源码流程抄过来；放 FFB2 订阅 + 初始读取之后）：
            // 设备只在状态真正变化时才发通知，FFB2 初始读取又回空，所以连上后 App 本来
            // 不知道设备状态。2026-12-03 用户实测：发命令 0x00（"all"，数据 [0]）1 秒内
            // 就换回一条完整 0x53 状态帧——这才是有效的状态查询（0x53 查询已证实无效）。
            // 握手跑在后台任务里，不阻塞连接流程；断开时取消。
            StartHandshake();
            // 30 秒定时刷新也从这次连接开始跑（收到第一条状态帧后才真正发 all；断开/切后台时停掉）。
            StartPeriodicRefresh();

            // FFB5 指示通道：只观察上报，不发命令。
            try
            {
                var indicate = characteristics.FirstOrDefault(c => HeaterProtocol.MatchesShortUuid(c.Id, HeaterProtocol.IndicateShortUuid));
                if (indicate is not null)
                {
                    _indicateChar = indicate;
                    _indicateChar.ValueUpdated += (_, e) =>
                        WriteLog($"FFB5 上报：{HeaterProtocol.ToHexString(e.Characteristic.Value)}");
                    await _indicateChar.StartUpdatesAsync();
                    WriteLog("已订阅 FFB5 指示通道（只观察上报）。");
                }
                else
                {
                    WriteLog("FFB5 指示通道：未发现。");
                }
            }
            catch (Exception ex)
            {
                WriteLog($"FFB5 订阅失败（可忽略）：{ex.Message}");
            }
        }
        catch (Exception ex)
        {
            WriteLog($"连接失败：{ex.GetType().Name}：{ex.Message}");
            IsConnected = false;
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>断开。manual=true（用户点的断开）会暂停自动重连，直到下次手动连接或重开自动连接开关。</summary>
    public async Task DisconnectAsync(bool manual)
    {
        StopHandshake(); // 停掉 all 轮询和 ping 心跳
        StopPeriodicRefresh(); // 停掉 30 秒定时刷新
        if (manual)
        {
            _userDisconnected = true;
            WriteLog("已手动断开，自动重连已暂停（点“连接”或重开“自动连接”开关可恢复）。");
        }

        try
        {
            if (_notifyChar is not null)
            {
                _notifyChar.ValueUpdated -= OnNotifyValueUpdated;
                await _notifyChar.StopUpdatesAsync();
            }
            if (_indicateChar is not null)
            {
                await _indicateChar.StopUpdatesAsync();
                _indicateChar = null;
            }
        }
        catch (Exception ex)
        {
            WriteLog($"取消订阅失败（可忽略）：{ex.Message}");
        }

        _writeChar = null;
        _notifyChar = null;
        _backupWriteChar = null;
        // 注意（2026-12-03 后台返回修复）：断开时不再把 _statusReceived 清掉——
        // LastStatus 保留上次的状态，界面继续显示它，只用“未连接”标识区分；
        // 下次连上时 ConnectInnerAsync 里会重新置 false、等新的状态帧。

        if (_device is not null)
        {
            var adapter = Adapter;
            if (adapter is not null)
            {
                try { await adapter.DisconnectDeviceAsync(_device); } catch { /* 已断开 */ }
            }
            _device = null;
        }

        if (IsConnected)
        {
            IsConnected = false;
            ConnectedDeviceName = null;
            ConnectionChanged?.Invoke(this, EventArgs.Empty);
            if (!manual)
                WriteLog("连接已断开。");
        }
    }

    private void OnDeviceConnected(object? sender, DeviceEventArgs e)
        => WriteLog($"系统事件：设备已连接 {e.Device.Name}");

    private void OnDeviceDisconnected(object? sender, DeviceEventArgs e)
    {
        StopHandshake();
        StopPeriodicRefresh();
        WriteLog($"系统事件：设备已断开 {e.Device.Name}");
        IsConnected = false;
        // _statusReceived 不清（2026-12-03 后台返回修复）：保留上次的状态显示，只标“未连接”。
        ConnectedDeviceName = null;
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
        if (AutoConnect && !_userDisconnected)
            WriteLog("将自动重连（退避重试）。");
    }

    private void OnDeviceConnectionLost(object? sender, DeviceEventArgs e)
    {
        StopHandshake();
        StopPeriodicRefresh();
        WriteLog($"系统事件：连接丢失 {e.Device.Name}，如在范围内将自动重连。");
        IsConnected = false;
        // _statusReceived 不清（2026-12-03 后台返回修复）：保留上次的状态显示，只标“未连接”。
        ConnectedDeviceName = null;
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------------- 收发 ----------------

    private void OnNotifyValueUpdated(object? sender, CharacteristicUpdatedEventArgs e)
        => HandleStatusBytes(e.Characteristic.Value, "FFB2 通知");

    private void HandleStatusBytes(byte[] data, string source)
    {
        LastRxHex = HeaterProtocol.ToHexString(data);
        if (HeaterProtocol.TryParseStatusFrame(data, out var status) && status is not null)
        {
            LastStatus = status;
            _statusReceived = true;
            WriteLog($"{source}：{LastRxHex} → {status.ToDisplayString()}");
            StatusReceived?.Invoke(this, status);
        }
        else
        {
            WriteLog($"{source}：收到无效状态帧 {LastRxHex}（校验/长度/帧头不对，已忽略）。");
        }
    }

    private byte NextSequence()
    {
        if (FixedSequence)
            return 1;
        lock (_lock)
        {
            _sequence = _sequence >= 255 ? (byte)1 : (byte)(_sequence + 1);
            return _sequence;
        }
    }

    /// <summary>发一条单属性控制帧（写 FFB1）。默认 Write Without Response，失败自动 fallback 到 Write。</summary>
    public async Task<bool> SendCommandAsync(byte command, byte value, string description)
    {
        if (!IsConnected || _writeChar is null)
        {
            WriteLog($"未连接，命令未发送：{description}");
            return false;
        }

        var frame = HeaterProtocol.BuildControlFrame(command, value, NextSequence());
        LastTxHex = HeaterProtocol.ToHexString(frame);
        WriteLog($"TX {description}：{LastTxHex}");
        return await WriteFrameAsync(frame, _writeChar);
    }

    /// <summary>
    /// 发一条自定义命令（调试区“自定义命令测试”用，语音候选命令就靠它试，不用每次改代码重编）。
    /// 组帧格式与小程序 controlDevice 一致：AA &lt;2+数据长度&gt; &lt;序号&gt; &lt;命令&gt; &lt;数据...&gt; &lt;校验&gt; 55，
    /// 序号走现有的 NextSequence()。数据最多 8 字节，超了不发只记日志。
    /// 写通道看 WriteCustomViaBackupChannel：默认关 = 写 FFB1；打开后写已发现的 FFB4
    /// （FFB4 没发现时不发、只记日志）。日志里写明这次是写 FFB1 还是 FFB4。
    /// </summary>
    public async Task<bool> SendCustomCommandAsync(byte command, byte[] data, string description)
    {
        if (!IsConnected)
        {
            WriteLog($"未连接，命令未发送：{description}");
            return false;
        }
        // 写 FFB4 的开关只影响自定义命令；其他按钮走 SendCommandAsync，永远写 FFB1。
        var viaBackup = WriteCustomViaBackupChannel;
        var target = viaBackup ? _backupWriteChar : _writeChar;
        if (target is null)
        {
            WriteLog(viaBackup
                ? $"未发送：{description}——“写 FFB4”开关开了，但本次连接没发现 FFB4 特征（或已断开）。"
                : $"未连接，命令未发送：{description}");
            return false;
        }
        if (data is null || data.Length == 0 || data.Length > 8)
        {
            WriteLog($"自定义命令未发送：数据必须是 1~8 字节（{description}）。");
            return false;
        }

        var frame = HeaterProtocol.BuildCustomFrame(command, data, NextSequence());
        LastTxHex = HeaterProtocol.ToHexString(frame);
        WriteLog($"TX {description}（{(viaBackup ? "FFB4" : "FFB1")}）：{LastTxHex}");
        return await WriteFrameAsync(frame, target);
    }

    /// <summary>把一帧写到指定特征（FFB1 或 FFB4）：默认 Write Without Response，失败自动 fallback 到 Write（带响应）。</summary>
    private async Task<bool> WriteFrameAsync(byte[] frame, ICharacteristic target)
    {
        // Plugin.BLE 3.x 的写类型不是 WriteAsync 的参数，而是 ICharacteristic.WriteType 属性。
        try
        {
            target.WriteType = CharacteristicWriteType.WithoutResponse;
            await target.WriteAsync(frame);
            WriteLog("写入成功（Write Without Response）。");
            return true;
        }
        catch (Exception ex)
        {
            WriteLog($"Write Without Response 失败：{ex.Message}，改试 Write（带响应）…");
        }

        try
        {
            target.WriteType = CharacteristicWriteType.WithResponse;
            await target.WriteAsync(frame);
            WriteLog("写入成功（Write，带响应）。");
            return true;
        }
        catch (Exception ex)
        {
            WriteLog($"写入失败：{ex.Message}");
            return false;
        }
    }

    public Task<bool> SendPowerAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdPower, (byte)(on ? 1 : 0), $"电源{(on ? "开" : "关")}");
    public Task<bool> SendShakeAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdShakeHead, (byte)(on ? 1 : 0), $"摇头{(on ? "开" : "关")}");
    public Task<bool> SendLevelAsync(byte level) => SendCommandAsync(HeaterProtocol.CmdLevel, level, $"档位 {level}");
    public Task<bool> SendTimingOffAsync(int hours) => SendCommandAsync(HeaterProtocol.CmdTimingOff, (byte)Math.Clamp(hours, 0, 24), hours == 0 ? "定时取消" : $"定时关机 {hours} 小时");
    public Task<bool> SendTemperatureAsync(int tempC) => SendCommandAsync(HeaterProtocol.CmdTargetTemperature, (byte)Math.Clamp(tempC, HeaterProtocol.MinTemperature, HeaterProtocol.MaxTemperature), $"目标温度 {tempC}°C");
    public Task<bool> SendEcoAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdSaveEnergy, (byte)(on ? 1 : 0), $"节能{(on ? "开" : "关")}");
    public Task<bool> SendVoiceAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdVoice, (byte)(on ? 1 : 0), $"语音{(on ? "开" : "关")}");
    public Task<bool> SendChildLockAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdChildLock, (byte)(on ? 1 : 0), $"童锁{(on ? "开" : "关")}");
    public Task<bool> SendIntelligentAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdIntelligent, (byte)(on ? 1 : 0), $"智能{(on ? "开" : "关")}");
    public Task<bool> SendSleepAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdSleep, (byte)(on ? 1 : 0), $"睡眠{(on ? "开" : "关")}");
    public Task<bool> SendScreenAsync(bool on) => SendCommandAsync(HeaterProtocol.CmdScreen, (byte)(on ? 1 : 0), $"屏幕{(on ? "亮" : "息")}");

    // ---------------- 连上自动握手（小程序流程） ----------------

    /// <summary>启动本次连接的握手任务（后台跑，不阻塞连接流程；断开时取消）。</summary>
    private void StartHandshake()
    {
        try { _handshakeCts?.Cancel(); } catch { /* 忽略 */ }
        _handshakeCts?.Dispose();
        _handshakeCts = new CancellationTokenSource();
        _ = HandshakeLoopAsync(_handshakeCts.Token);
    }

    /// <summary>停掉握手任务（断开 / 连接丢失时调用）。</summary>
    private void StopHandshake()
    {
        try { _handshakeCts?.Cancel(); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 握手流程（2026-12-03，按小程序源码抄过来）：
    /// 1. 没收到状态帧时，每 2 秒发一次 "all"（命令 0x00、数据 [0]），直到收到第一条
    ///    状态帧为止——这是唯一证实有效的状态查询，收到就说明状态已同步，电源按钮
    ///    不会再发错命令。
    /// 2. 收到第一条状态帧后发 "wakeUp"（0xFE、数据 [0]），1 秒后发
    ///    "isCloseCustomVoice"（0xF8、数据 [0]）。真机上设备不回 0xFE 回复
    ///    （2026-12-03 两次无回音），照发即可，不用等回音。
    /// 3. 连接期间每 20 秒发一次 "ping"（0xFF、数据 [0]）心跳。
    /// 握手帧一律写 FFB1（不走自定义命令的 FFB4 开关），序号走现有递增序号。
    /// </summary>
    private async Task HandshakeLoopAsync(CancellationToken token)
    {
        try
        {
            // 第 1 步：all 轮询，直到收到第一条状态帧（或断开/取消）。
            while (IsConnected && !_statusReceived && !token.IsCancellationRequested)
            {
                await SendHandshakeCommandAsync(HeaterProtocol.CmdQueryAll, "查询状态（all）", token);
                if (_statusReceived || token.IsCancellationRequested)
                    break;
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }

            if (!IsConnected || token.IsCancellationRequested)
                return;
            if (!_statusReceived)
                return;

            // 第 2 步：收到第一条状态帧 → wakeUp，1 秒后 isCloseCustomVoice。
            WriteLog("已收到第一条状态帧，握手：发 wakeUp（FE 00）…");
            await SendHandshakeCommandAsync(HeaterProtocol.CmdWakeUp, "唤醒（wakeUp）", token);
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            if (!IsConnected || token.IsCancellationRequested)
                return;
            WriteLog("握手：发 isCloseCustomVoice（F8 00）…");
            await SendHandshakeCommandAsync(HeaterProtocol.CmdIsCloseCustomVoice, "查询自定义语音关闭状态（isCloseCustomVoice）", token);

            // 第 3 步：ping 心跳，每 20 秒一次，直到断开/取消。
            while (IsConnected && !token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                if (!IsConnected || token.IsCancellationRequested)
                    break;
                await SendHandshakeCommandAsync(HeaterProtocol.CmdPing, "心跳（ping）", token);
            }
        }
        catch (OperationCanceledException)
        {
            // 断开时取消握手，正常情况，不记为错误。
        }
        catch (Exception ex)
        {
            WriteLog($"握手任务异常：{ex.GetType().Name}：{ex.Message}");
        }
    }

    /// <summary>发一条握手帧（all / wakeUp / isCloseCustomVoice / ping）：命令 + 数据 [0]，写 FFB1。</summary>
    private async Task<bool> SendHandshakeCommandAsync(byte command, string description, CancellationToken token)
    {
        if (!IsConnected || _writeChar is null || token.IsCancellationRequested)
            return false;
        var frame = HeaterProtocol.BuildCustomFrame(command, new byte[] { 0x00 }, NextSequence());
        LastTxHex = HeaterProtocol.ToHexString(frame);
        WriteLog($"TX {description}：{LastTxHex}");
        return await WriteFrameAsync(frame, _writeChar);
    }

    /// <summary>
    /// 手动“查询状态”（调试区按钮用）：点一下发一次 "all"（命令 0x00、数据 [0]），
    /// 设备应回一条完整 0x53 状态帧。写 FFB1，不走自定义命令的 FFB4 开关。
    /// </summary>
    public async Task<bool> SendQueryAllAsync()
    {
        if (!IsConnected || _writeChar is null)
        {
            WriteLog("未连接，查询状态未发送。");
            return false;
        }
        var frame = HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdQueryAll, new byte[] { 0x00 }, NextSequence());
        LastTxHex = HeaterProtocol.ToHexString(frame);
        WriteLog($"TX 查询状态（all）：{LastTxHex}");
        return await WriteFrameAsync(frame, _writeChar);
    }

    // ---------------- 前台恢复 / 定时刷新（2026-12-03 后台返回修复） ----------------

    /// <summary>App 切到后台时调用（App.OnSleep）：停掉 30 秒定时刷新（断开/后台不发 all）；自动重连循环不停，回来还能继续。</summary>
    public void OnAppBackgrounded()
    {
        _isForeground = false;
        StopPeriodicRefresh();
        WriteLog("App 切到后台：停止定时刷新状态（回到前台再启动）。");
    }

    /// <summary>
    /// App 回到前台时调用（App.OnResume 和 MainPage.OnAppearing 都会调，方法内有节流）：
    /// 连着 → 立即发一次 all 刷新状态，并启动 30 秒定时刷新；
    /// 没连着 → 重置退避、打断退避等待、确保自动连接循环在跑，立刻重扫重连。
    /// 内部自己 catch 异常，fire-and-forget 调用方安全。
    /// </summary>
    public async Task OnAppForegroundedAsync()
    {
        _isForeground = true;
        try
        {
            if (IsConnected)
            {
                StartPeriodicRefresh();
                var now = DateTime.UtcNow;
                if (now - _lastForegroundRefreshUtc >= TimeSpan.FromSeconds(2))
                {
                    _lastForegroundRefreshUtc = now;
                    WriteLog("回到前台：立即发一次 all 刷新状态。");
                    await SendQueryAllAsync();
                }
                else
                {
                    WriteLog("回到前台：2 秒内已刷新过，跳过这次立即查询。");
                }
            }
            else
            {
                WriteLog("回到前台：未连接，立即重新扫描连接。");
                _reconnectAttempt = 0;
                CancelBackoffDelay();
                StartAutoConnectLoop();
            }
        }
        catch (Exception ex)
        {
            WriteLog($"前台恢复处理异常：{ex.GetType().Name}：{ex.Message}");
        }
    }

    /// <summary>启动 30 秒定时刷新（连上/回到前台时调用；已在跑时先停掉旧的再启动，保证只有一个循环）。</summary>
    private void StartPeriodicRefresh()
    {
        StopPeriodicRefresh();
        _refreshCts = new CancellationTokenSource();
        _ = PeriodicRefreshLoopAsync(_refreshCts.Token);
    }

    /// <summary>停掉 30 秒定时刷新（断开/切后台时调用）。</summary>
    private void StopPeriodicRefresh()
    {
        try { _refreshCts?.Cancel(); } catch { /* 忽略 */ }
        _refreshCts = null;
    }

    /// <summary>
    /// 定时刷新循环：连着且在前台且已收到过状态时，每 30 秒发一次 all（00 00）刷新状态。
    /// 没收到过状态时跳过（握手里的 all 轮询已经在 2 秒一发地问了）；断开/切后台时循环停掉。
    /// 和已有的每 20 秒 ping（FF）不冲突：两个都是小帧，各发各的。
    /// </summary>
    private async Task PeriodicRefreshLoopAsync(CancellationToken token)
    {
        try
        {
            while (IsConnected && !token.IsCancellationRequested)
            {
                await Task.Delay(PeriodicRefreshInterval, token);
                if (!IsConnected || token.IsCancellationRequested)
                    break;
                if (!_isForeground)
                    continue;
                if (!_statusReceived)
                    continue;
                WriteLog("定时刷新：发 all（00 00）刷新状态。");
                await SendQueryAllAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // 断开/切后台时取消，正常情况。
        }
        catch (Exception ex)
        {
            WriteLog($"定时刷新任务异常：{ex.GetType().Name}：{ex.Message}");
        }
    }

    // ---------------- 匹配 / 权限 ----------------

    /// <summary>目标匹配：名称等于 UAF028，或蓝牙地址等于 20:23:07:F1:AF:87，任一命中即是目标。</summary>
    public static bool IsTargetDevice(string? name, string? address)
    {
        if (!string.IsNullOrEmpty(name) &&
            string.Equals(name.Trim(), HeaterProtocol.TargetDeviceName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(address) &&
            string.Equals(address.Trim(), HeaterProtocol.TargetDeviceAddress, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static DiscoveredDevice ToDiscoveredDevice(IDevice device)
    {
        var name = GetAdvertisedName(device);
        var address = GetDeviceAddress(device);
        return new DiscoveredDevice
        {
            Device = device,
            Name = name ?? string.Empty,
            Address = address,
            Rssi = device.Rssi,
            IsTarget = IsTargetDevice(name, address),
            AdvertisesHeaterService = AdvertisesService(device, 0xFFB0),
        };
    }

    private static string? GetAdvertisedName(IDevice device)
    {
        if (!string.IsNullOrEmpty(device.Name))
            return device.Name;
        // 有些设备名称只在广播包里：找 Complete Local Name (0x09) / Shortened (0x08)
        foreach (var record in device.AdvertisementRecords ?? Array.Empty<AdvertisementRecord>())
        {
            if ((record.Type == AdvertisementRecordType.CompleteLocalName || record.Type == AdvertisementRecordType.ShortLocalName) && record.Data is { Length: > 0 })
            {
                try { return Encoding.UTF8.GetString(record.Data); } catch { /* 忽略 */ }
            }
        }
        return null;
    }

    private static bool AdvertisesService(IDevice device, ushort serviceUuid16)
    {
        foreach (var record in device.AdvertisementRecords ?? Array.Empty<AdvertisementRecord>())
        {
            if ((record.Type == AdvertisementRecordType.UuidsComplete16Bit || record.Type == AdvertisementRecordType.UuidsIncomple16Bit) && record.Data is { Length: >= 2 })
            {
                for (var i = 0; i + 1 < record.Data.Length; i += 2)
                {
                    var uuid = (ushort)(record.Data[i] | (record.Data[i + 1] << 8));
                    if (uuid == serviceUuid16)
                        return true;
                }
            }
        }
        return false;
    }

    private static string? GetDeviceAddress(IDevice device)
    {
#if ANDROID
        // Android 上 Plugin.BLE 的 IDevice 没有地址属性，从原生设备取 MAC 地址。
        // iOS 不提供 MAC 地址，地址匹配只在 Android 生效，名称匹配双端都可用。
        if (device.NativeDevice is BluetoothDevice native)
            return native.Address;
#endif
        return null;
    }

    /// <summary>
    /// 权限检查/申请。必须在主线程上调用（权限弹窗只能在主线程弹）：
    /// 后台线程调它时自动切到主线程。MainPage 在 OnAppearing 里先调一次，
    /// 拿到结果再启动自动连接循环；被拒也只记日志、返回 false，不崩溃。
    ///
    /// 定位权限（2026-12-02 修复，之前每次打开 App 都弹定位权限）：
    /// Android 12+（API 31+）时完全跳过定位权限的检查和申请——Manifest 里
    /// BLUETOOTH_SCAN 已声明 neverForLocation（App 只用扫描匹配设备名/地址连接，
    /// 不用蓝牙推断位置），系统不再要求定位权限；只申请蓝牙权限。
    /// API 30 及以下仍按原来那样申请定位（低版本扫 BLE 必须有定位权限才有结果），
    /// 但每个 App 启动会话里最多申请一次，已拒绝的不再反复弹。
    /// </summary>
    public async Task<bool> EnsurePermissionsAsync()
    {
        if (!MainThread.IsMainThread)
            return await MainThread.InvokeOnMainThreadAsync(EnsurePermissionsAsync);
        try
        {
            var bluetooth = await Permissions.CheckStatusAsync<Permissions.Bluetooth>();
            if (bluetooth != PermissionStatus.Granted && !_bluetoothPermissionRequested)
            {
                _bluetoothPermissionRequested = true;
                bluetooth = await Permissions.RequestAsync<Permissions.Bluetooth>();
            }

            if (bluetooth != PermissionStatus.Granted)
            {
                WriteLog("未授予蓝牙权限（BLUETOOTH_SCAN / BLUETOOTH_CONNECT），无法扫描连接。请在系统设置里允许。");
                return false;
            }

            // Android 12+：BLUETOOTH_SCAN 已声明 neverForLocation，不再请求定位权限。
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                if (!_locationSkipLogged)
                {
                    _locationSkipLogged = true;
                    WriteLog("Android 12+ 且 BLUETOOTH_SCAN 已声明 neverForLocation，不再请求定位权限。");
                }
                return true;
            }

            // API 30 及以下：BLE 扫描必须有定位权限，仍申请，但每个启动会话只申请一次。
            var location = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
            if (location != PermissionStatus.Granted && !_locationPermissionRequested)
            {
                _locationPermissionRequested = true;
                location = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            }
            if (location != PermissionStatus.Granted)
                WriteLog("未授予定位权限：低版本 Android 扫 BLE 需要定位权限，请在系统设置里允许，否则可能扫不到设备。");
            return true;
        }
        catch (Exception ex)
        {
            WriteLog($"权限检查异常：{ex.Message}");
            return false;
        }
    }
}
