using Heater.Core;

namespace Heater.Core.Tests;

/// <summary>协议单测：对照 PROTOCOL.md 里的帧表，校验和与温度编码必须逐字一致。</summary>
public sealed class HeaterProtocolTests
{
    [Fact]
    public void FullGuidFor_UsesNonStandard9BBaseUuid()
    {
        // 2026-12-02 实机日志证实：设备上报的是 00805F9B34FB，不是标准 00805F9A34FB
        Assert.Equal(Guid.Parse("0000ffb0-0000-1000-8000-00805f9b34fb"),
            HeaterProtocol.FullGuidFor(0xFFB0));
        Assert.Equal(Guid.Parse("0000ffb1-0000-1000-8000-00805f9b34fb"),
            HeaterProtocol.WriteCharacteristicUuid);
        Assert.Equal(Guid.Parse("0000ffb2-0000-1000-8000-00805f9b34fb"),
            HeaterProtocol.NotifyCharacteristicUuid);
    }

    [Theory]
    [InlineData("0000ffb0-0000-1000-8000-00805f9b34fb", 0xFFB0, true)] // 设备上报的 9B 版
    [InlineData("0000ffb0-0000-1000-8000-00805f9a34fb", 0xFFB0, true)] // 标准 9A 版也接受（宽容匹配）
    [InlineData("0000ffb1-0000-1000-8000-00805f9b34fb", 0xFFB0, false)] // 短 UUID 不同
    [InlineData("00001800-0000-1000-8000-00805f9b34fb", 0xFFB0, false)] // 0x1800 不是 FFB0
    [InlineData("12345678-1234-1234-1234-123456789abc", 0xFFB0, false)] // 非蓝牙基 UUID 不匹配
    public void MatchesShortUuid_MatchesBy16BitShortUuid(string guid, ushort shortUuid, bool expected)
    {
        Assert.Equal(expected, HeaterProtocol.MatchesShortUuid(Guid.Parse(guid), shortUuid));
    }

    [Fact]
    public void Temperature23_MatchesVerifiedFrame()
    {
        // PROTOCOL.md：23°C 已实测成功
        var frame = HeaterProtocol.BuildTemperatureFrame(23, 0x01);
        Assert.Equal("AA-03-01-06-17-21-55", HeaterProtocol.ToHexString(frame));
    }

    [Theory]
    [InlineData(18, "AA-03-01-06-12-1C-55")]
    [InlineData(20, "AA-03-01-06-14-1E-55")]
    [InlineData(25, "AA-03-01-06-19-23-55")]
    [InlineData(35, "AA-03-01-06-23-2D-55")]
    public void TemperatureFrames_MatchProtocolTable(int temp, string expectedHex)
    {
        Assert.Equal(expectedHex, HeaterProtocol.ToHexString(HeaterProtocol.BuildTemperatureFrame(temp, 0x01)));
    }

    [Theory]
    [InlineData(17, 18)] // 低于下限 clamp 到 18
    [InlineData(36, 35)] // 高于上限 clamp 到 35
    public void Temperature_OutOfRange_Clamps(int input, int expected)
    {
        var frame = HeaterProtocol.BuildTemperatureFrame(input, 0x01);
        Assert.Equal((byte)expected, frame[4]);
    }

    [Fact]
    public void PowerOnFrame_MatchesProtocolTable()
    {
        Assert.Equal("AA-03-01-01-01-06-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildControlFrame(HeaterProtocol.CmdPower, 0x01, 0x01)));
    }

    [Fact]
    public void VoiceCommand_Is0F_Not0B()
    {
        // 2026-12-03 用户实测：语音是 voiceControl 0x0F（0F 01 开 / 0F 00 关）；
        // heaterKey2Dp 里的 voiceaAnnounce 0x0B 已证实设备不认，绝不能再用 0B 发语音。
        Assert.Equal(0x0F, HeaterProtocol.CmdVoice);
    }

    [Fact]
    public void VoiceOnOffFrames_MatchVerifiedCommands()
    {
        // 语音开（序号 01）：AA 03 01 0F 01 14 55；校验 = 03+01+0F+01 = 0x14
        Assert.Equal("AA-03-01-0F-01-14-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildControlFrame(HeaterProtocol.CmdVoice, 0x01, 0x01)));
        // 语音关（序号 01）：AA 03 01 0F 00 13 55；校验 = 03+01+0F+00 = 0x13
        Assert.Equal("AA-03-01-0F-00-13-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildControlFrame(HeaterProtocol.CmdVoice, 0x00, 0x01)));
    }

    [Fact]
    public void HandshakeFrames_MatchMiniProgramFlow()
    {
        // "all" 查询状态（序号 01）：AA 03 01 00 00 04 55；校验 = 03+01+00+00 = 0x04。
        // 2026-12-03 用户实测：这帧 1 秒内换回一条完整 0x53 状态帧。
        Assert.Equal("AA-03-01-00-00-04-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdQueryAll, new byte[] { 0x00 }, 0x01)));
        // "wakeUp"（序号 01）：AA 03 01 FE 00 02 55；校验 = 03+01+FE+00 = 0x02（进位丢弃）。
        Assert.Equal("AA-03-01-FE-00-02-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdWakeUp, new byte[] { 0x00 }, 0x01)));
        // "isCloseCustomVoice"（序号 01）：AA 03 01 F8 00 FC 55；校验 = 03+01+F8+00 = 0xFC。
        Assert.Equal("AA-03-01-F8-00-FC-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdIsCloseCustomVoice, new byte[] { 0x00 }, 0x01)));
        // "ping" 心跳（序号 01）：AA 03 01 FF 00 03 55；校验 = 03+01+FF+00 = 0x03（进位丢弃）。
        Assert.Equal("AA-03-01-FF-00-03-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdPing, new byte[] { 0x00 }, 0x01)));
    }

    [Fact]
    public void CustomFrame_OneByteData_MatchesControlFrame()
    {
        // 语音开（序号 01）：AA 03 01 0F 01 14 55；校验 = 03+01+0F+01 = 0x14
        Assert.Equal("AA-03-01-0F-01-14-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdVoice, new byte[] { 0x01 }, 0x01)));
        // 语音关（序号 01）：AA 03 01 0F 00 13 55；校验 = 03+01+0F+00 = 0x13
        Assert.Equal("AA-03-01-0F-00-13-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdVoice, new byte[] { 0x00 }, 0x01)));
        // 1 字节数据时与 BuildControlFrame 完全相同
        Assert.Equal(
            HeaterProtocol.ToHexString(HeaterProtocol.BuildControlFrame(HeaterProtocol.CmdVoice, 0x01, 0x01)),
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(HeaterProtocol.CmdVoice, new byte[] { 0x01 }, 0x01)));
    }

    [Fact]
    public void CustomFrame_TwoByteData_LengthAndChecksumGrow()
    {
        // 两字节帧的组帧数学（只验算长度/校验，不代表该命令有效）：
        // 旧语音命令 0B + 数据 01 00（序号 01）：长度 04，校验 = 04+01+0B+01+00 = 0x11。
        // 0B 01 00 已证实设备不认（2026-12-02 日志：12 次无回音），这里只用它验算帧格式。
        Assert.Equal("AA-04-01-0B-01-00-11-55",
            HeaterProtocol.ToHexString(HeaterProtocol.BuildCustomFrame(0x0B, new byte[] { 0x01, 0x00 }, 0x01)));
    }

    [Fact]
    public void ParseStatusFrame_ValidFrame_ParsesAllFields()
    {
        // PROTOCOL.md 验算过的例子：开机、智能开、25°C、亮屏；摇头/童锁/ECO/睡眠/语音关
        var data = Convert.FromHexString("AA0F005301000000010000190001007E55");
        Assert.True(HeaterProtocol.TryParseStatusFrame(data, out var status));
        Assert.NotNull(status);
        Assert.True(status!.Power);
        Assert.Equal(25, status.Temperature);
        Assert.True(status.ScreenOn);
        Assert.True(status.Intelligent);
        Assert.False(status.VoiceOn);
        Assert.False(status.ShakeHead);
        Assert.Equal(HeaterLevel.Auto, status.Level);
        Assert.Equal(0, status.TimerHours);
    }

    [Fact]
    public void ParseStatusFrame_BadChecksum_Rejected()
    {
        var data = Convert.FromHexString("AA0F005301000000010000190001007F55"); // 校验位改错
        Assert.False(HeaterProtocol.TryParseStatusFrame(data, out _));
    }

    [Fact]
    public void ParseStatusFrame_WrongLength_Rejected()
    {
        Assert.False(HeaterProtocol.TryParseStatusFrame(new byte[7], out _));
        Assert.False(HeaterProtocol.TryParseStatusFrame(null, out _));
    }

    [Fact]
    public void ParseStatusFrame_LevelAndModes_Parsed()
    {
        // 摆头开、童锁开、二档、ECO 开、定时 3h：校验 = 字节 1~14 相加 = 0x83
        var data = Convert.FromHexString("AA0F005301010102000100160301018355");
        Assert.True(HeaterProtocol.TryParseStatusFrame(data, out var status));
        Assert.NotNull(status);
        Assert.True(status!.ShakeHead);
        Assert.True(status.ChildLock);
        Assert.Equal(HeaterLevel.Two, status.Level);
        Assert.True(status.Eco);
        Assert.Equal(3, status.TimerHours);
        Assert.Equal(22, status.Temperature);
    }
}
