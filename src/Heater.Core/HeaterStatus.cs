namespace Heater.Core;

/// <summary>档位：状态帧字节 7 的含义（00 自动 / 01 一档 / 02 二档 / 03 自然风）。</summary>
public enum HeaterLevel
{
    Auto = 0,
    One = 1,
    Two = 2,
    Natural = 3,
}

/// <summary>从 17 字节状态帧解析出的设备状态（FFB2 Notify 上报）。</summary>
public sealed class HeaterStatus
{
    public bool Power { get; set; }
    public bool ShakeHead { get; set; }
    public bool ChildLock { get; set; }
    public HeaterLevel Level { get; set; }
    public bool Intelligent { get; set; }
    public bool Eco { get; set; }
    public bool Sleep { get; set; }
    public int Temperature { get; set; }
    public int TimerHours { get; set; }
    public bool ScreenOn { get; set; }
    public bool VoiceOn { get; set; }

    public string LevelText => Level switch
    {
        HeaterLevel.One => "一档",
        HeaterLevel.Two => "二档",
        HeaterLevel.Natural => "自然风",
        _ => "自动",
    };

    public string ToDisplayString() =>
        $"电源:{(Power ? "开" : "关")} 温度:{Temperature}°C 档位:{LevelText} " +
        $"摇头:{(ShakeHead ? "开" : "关")} 智能:{(Intelligent ? "开" : "关")} " +
        $"节能:{(Eco ? "开" : "关")} 睡眠:{(Sleep ? "开" : "关")} " +
        $"童锁:{(ChildLock ? "开" : "关")} 语音:{(VoiceOn ? "开" : "关")} " +
        $"屏幕:{(ScreenOn ? "亮" : "息")} 定时:{(TimerHours == 0 ? "取消" : $"{TimerHours}小时")}";
}
