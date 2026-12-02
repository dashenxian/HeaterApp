namespace HeaterApp.Services;

/// <summary>
/// 崩溃兜底日志：写到 FileSystem.CacheDirectory/crash.log（不需要额外存储权限）。
/// 写日志本身绝不能再抛异常；安装处理器是幂等的，多处调用也不会重复订阅。
/// 下次启动时 MainPage 会把 crash.log 的内容显示在日志区，方便用户复制发回。
/// </summary>
public static class CrashLog
{
    private static bool _installed;
    private static readonly object _lock = new();

    public static string FilePath
    {
        get
        {
            try
            {
                return Path.Combine(FileSystem.CacheDirectory, "crash.log");
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    public static void InstallHandlers()
    {
        lock (_lock)
        {
            if (_installed)
                return;
            _installed = true;
        }

        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                Write(ex, "AppDomain.UnhandledException");
            };
        }
        catch { /* 兜底本身不能崩 */ }

        try
        {
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Write(e.Exception, "TaskScheduler.UnobservedTaskException");
                try { e.SetObserved(); } catch { /* 忽略 */ }
            };
        }
        catch { /* 兜底本身不能崩 */ }
    }

    public static void Write(Exception? ex, string source)
    {
        try
        {
            var path = FilePath;
            if (string.IsNullOrEmpty(path))
                return;
            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\r\n" +
                       $"类型：{ex?.GetType().FullName ?? "(未知)"}\r\n" +
                       $"消息：{ex?.Message ?? "(无异常对象)"}\r\n" +
                       $"堆栈：\r\n{ex?.StackTrace ?? "(无堆栈)"}\r\n" +
                       "----\r\n";
            File.AppendAllText(path, text);
        }
        catch { /* 写日志绝不能再抛 */ }
    }

    /// <summary>读出上次的崩溃日志（没有则 null）。读失败也返回 null，不抛。</summary>
    public static string? ReadIfExists()
    {
        try
        {
            var path = FilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;
            var text = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    public static void Clear()
    {
        try
        {
            var path = FilePath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                File.Delete(path);
        }
        catch { /* 忽略 */ }
    }
}
