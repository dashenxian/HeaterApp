using System.Globalization;

namespace Heater.Core;

/// <summary>
/// 智能语音取暖器 BLE 协议（见 ~/workspace/heater-app/PROTOCOL.md，协议以该文档为准）。
/// 纯 C#，不依赖 MAUI / BLE 库，可独立单测。
/// </summary>
public static class HeaterProtocol
{
    // ---- 设备信息（2026-12-02 用户确认） ----
    public const string TargetDeviceName = "UAF028";
    public const string TargetDeviceAddress = "20:23:07:F1:AF:87";

    // ---- BLE UUID ----
    // 注意（2026-12-02 实机日志证实）：这台取暖器固件用的不是蓝牙标准基 UUID
    // 00805F9A34FB，而是非标准基 UUID 00805F9B34FB——设备上报的服务就是
    // 0000ffb0-0000-1000-8000-00805f9b34fb（连 0x1800 那个标准服务上报的也是 9B 结尾）。
    // 代码之前按标准 9A 去比对完整 Guid，永远对不上，GetServicesAsync() 明明每次都
    // 找到了 FFB0 服务，代码却说“列表里没有 FFB0”而断连。nRF 只显示 16 位短 UUID
    // 0xFFB0，所以之前看不出来这一位差别。下面所有完整 UUID 一律用 9B 版。
    public const ushort ServiceShortUuid = 0xFFB0;
    public const ushort WriteShortUuid = 0xFFB1; // FFB1：控制写入
    public const ushort NotifyShortUuid = 0xFFB2; // FFB2：状态通知
    public const ushort BackupWriteShortUuid = 0xFFB4; // FFB4：备用写，初期不用
    public const ushort IndicateShortUuid = 0xFFB5; // FFB5：指示，初期只观察
    public const ushort CccdShortUuid = 0x2902; // 2902

    public static readonly Guid ServiceUuid = FullGuidFor(ServiceShortUuid);
    public static readonly Guid WriteCharacteristicUuid = FullGuidFor(WriteShortUuid);
    public static readonly Guid NotifyCharacteristicUuid = FullGuidFor(NotifyShortUuid);
    public static readonly Guid BackupWriteCharacteristicUuid = FullGuidFor(BackupWriteShortUuid);
    public static readonly Guid IndicateCharacteristicUuid = FullGuidFor(IndicateShortUuid);
    public static readonly Guid CccdUuid = FullGuidFor(CccdShortUuid);

    /// <summary>把 16 位短 UUID 按本设备固件的基 UUID（9B 版）展开成完整 128 位 Guid。</summary>
    public static Guid FullGuidFor(ushort shortUuid)
        => Guid.Parse($"0000{shortUuid:X4}-0000-1000-8000-00805F9B34FB");

    /// <summary>
    /// 宽容匹配：只要完整 Guid 等于 9B 版，或从 Guid 里拆出的 16 位短 UUID 等于给定值，
    /// 就算匹配。这样即使固件基 UUID 再变体（比如又出现 9A 版），也不会因为这一位断连。
    /// 明确比对的是 16 位短 UUID，不是只比前几个字符。
    /// </summary>
    public static bool MatchesShortUuid(Guid id, ushort shortUuid)
    {
        if (id == FullGuidFor(shortUuid))
            return true;
        // 16 位 UUID 的展开形式是 0000xxxx-0000-1000-8000-00805fXX34fb，
        // N 格式（无横线）下前 8 个十六进制字符就是 0000xxxx，短 UUID 在第 5~8 位。
        var hex = id.ToString("N");
        return hex.Length == 32
            && hex.StartsWith("0000", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(hex.AsSpan(4, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed)
            && parsed == shortUuid;
    }

    // ---- 控制命令（小程序 heaterKey2Dp；语音以 2026-12-03 用户实测为准） ----
    public const byte CmdPower = 0x01;
    public const byte CmdShakeHead = 0x02;
    public const byte CmdLevel = 0x03;
    public const byte CmdTimingOff = 0x05;
    public const byte CmdTargetTemperature = 0x06;
    public const byte CmdSaveEnergy = 0x09; // ECO
    // 语音（2026-12-03 用户实测：0F 01 开 / 0F 00 关；见 PROTOCOL.md）。
    // 注意：heaterKey2Dp 里还有一个 voiceaAnnounce = 0x0B，2026-12-02 实机日志证实
    // 设备根本不认 0B（0B 00/01/02、两字节 0B 01 00 全灭），不要再用 0B 发语音。
    // 这台机器的语音是 voiceControl = 0x0F。
    public const byte CmdVoice = 0x0F;
    public const byte CmdChildLock = 0x0D;
    public const byte CmdIntelligent = 0x16;
    public const byte CmdSleep = 0x17;
    public const byte CmdScreen = 0x1D;

    // ---- 握手 / 查询命令（小程序源码 controlDevice 的特殊命令号） ----
    // "all"：查询全部状态（数据 [0]），设备回一条 0x53 状态帧；2026-12-03 用户实测
    // AA-03-01-00-00-04-55 在 1 秒内换回完整状态帧，是唯一有效的状态查询。
    public const byte CmdQueryAll = 0x00;
    // "wakeUp"：唤醒语音模块（数据 [0]）；真机上设备不回 0xFE 回复（两次无回音），
    // 照发即可，不用等回音（抄小程序握手流程）。
    public const byte CmdWakeUp = 0xFE;
    // "isCloseCustomVoice"：查询自定义语音是否关闭（数据 [0]），小程序在 wakeUp 后 1 秒发。
    public const byte CmdIsCloseCustomVoice = 0xF8;
    // "ping"：心跳（数据 [0]），小程序每 20 秒发一次。
    public const byte CmdPing = 0xFF;

    // 档位值（控制帧）：01 一档 / 02 二档 / 03 自然风（状态帧另有 00 自动）
    public const byte LevelOne = 0x01;
    public const byte LevelTwo = 0x02;
    public const byte LevelNatural = 0x03;

    public const int MinTemperature = 18;
    public const int MaxTemperature = 35;

    /// <summary>校验和：字节相加取低 8 位。</summary>
    public static byte ComputeChecksum(ReadOnlySpan<byte> bytes)
    {
        var sum = 0;
        foreach (var b in bytes)
            sum += b;
        return (byte)(sum & 0xFF);
    }

    /// <summary>
    /// 组控制帧：AA 03 &lt;序号&gt; &lt;命令&gt; &lt;值&gt; &lt;校验&gt; 55（7 字节）。
    /// 校验 = 长度 + 序号 + 命令 + 值，相加取低 8 位。
    /// arrShift 说明（2026-12-02 已解包小程序源码核对）：小程序源码里控制帧组装完
    /// 还会执行 arrShift(frame, dataOffsetBit)，但这版小程序里 dataOffsetBit 恒等于 0
    ///（randomKey 初始化为 0 且从未被赋值；bleProtocolVersion 默认 0），所以 arrShift
    /// 就是原样返回，不做任何移位；空中实际发的帧就是这里组出来的原帧。不要实现移位。
    /// </summary>
    public static byte[] BuildControlFrame(byte command, byte value, byte sequence)
    {
        var frame = new byte[7];
        frame[0] = 0xAA;
        frame[1] = 0x03;
        frame[2] = sequence;
        frame[3] = command;
        frame[4] = value;
        frame[5] = ComputeChecksum(frame.AsSpan(1, 4));
        frame[6] = 0x55;
        return frame;
    }

    /// <summary>
    /// 组自定义命令帧（调试用，格式与小程序 controlDevice 完全一致）：
    /// AA &lt;2+数据长度&gt; &lt;序号&gt; &lt;命令&gt; &lt;数据...&gt; &lt;校验&gt; 55，
    /// 校验 = 从长度字节起（含长度、序号、命令、全部数据）累加取低 8 位。
    /// 数据 1 字节时与 BuildControlFrame 完全相同。数据最多 8 字节（调用方校验）。
    /// </summary>
    public static byte[] BuildCustomFrame(byte command, ReadOnlySpan<byte> data, byte sequence)
    {
        var frame = new byte[5 + data.Length + 1];
        frame[0] = 0xAA;
        frame[1] = (byte)(2 + data.Length);
        frame[2] = sequence;
        frame[3] = command;
        data.CopyTo(frame.AsSpan(4));
        frame[4 + data.Length] = ComputeChecksum(frame.AsSpan(1, 3 + data.Length));
        frame[5 + data.Length] = 0x55;
        return frame;
    }

    /// <summary>目标温度帧：温度 18~35°C 连续编码（值即摄氏度），超出范围 clamp。</summary>
    public static byte[] BuildTemperatureFrame(int temperatureC, byte sequence)
    {
        var temp = Math.Clamp(temperatureC, MinTemperature, MaxTemperature);
        return BuildControlFrame(CmdTargetTemperature, (byte)temp, sequence);
    }

    /// <summary>
    /// 解析 17 字节状态帧。校验失败 / 长度 / 帧头帧尾 / 命令字不对都返回 false，
    /// 绝不把坏帧当成状态同步到界面。
    /// </summary>
    public static bool TryParseStatusFrame(byte[]? data, out HeaterStatus? status)
    {
        status = null;
        if (data is null || data.Length != 17)
            return false;
        if (data[0] != 0xAA || data[1] != 0x0F || data[3] != 0x53 || data[16] != 0x55)
            return false;
        if (ComputeChecksum(data.AsSpan(1, 14)) != data[15])
            return false;

        status = new HeaterStatus
        {
            Power = data[4] != 0,
            ShakeHead = data[5] != 0,
            ChildLock = data[6] != 0,
            Level = data[7] switch
            {
                0x01 => HeaterLevel.One,
                0x02 => HeaterLevel.Two,
                0x03 => HeaterLevel.Natural,
                _ => HeaterLevel.Auto,
            },
            Intelligent = data[8] != 0,
            Eco = data[9] != 0,
            Sleep = data[10] != 0,
            Temperature = data[11],
            TimerHours = data[12],
            ScreenOn = data[13] != 0,
            VoiceOn = data[14] != 0,
        };
        return true;
    }

    /// <summary>字节数组转 "AA-03-01-06-17-21-55" 形式的 hex（日志用）。</summary>
    public static string ToHexString(byte[]? data)
        => data is null ? "(null)" : BitConverter.ToString(data);
}
