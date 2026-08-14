using Microsoft.Extensions.Logging;

namespace ClashVerge.Service;

/// <summary>
/// 往文件追加的极简日志。
///
/// 不用 EventLog 有两个原因：一是它依赖平台相关的
/// System.Diagnostics.EventLog.dll（躺在 runtimes/ 子目录里，很容易漏拷贝，
/// 漏了服务就直接起不来）；二是让用户去事件查看器翻日志，
/// 排障体验远不如安装目录下一个能直接打开的文本文件。
/// </summary>
public sealed class FileLoggerProvider(string filePath) : ILoggerProvider
{
    /// <summary>超过这个大小就轮转，避免长期运行把磁盘写满。</summary>
    private const long MaxBytes = 2 * 1024 * 1024;

    private readonly Lock _writeLock = new();

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(LogLevel level, string category, string message, Exception? exception)
    {
        // 只保留类名，去掉冗长的命名空间前缀。
        var shortCategory = category[(category.LastIndexOf('.') + 1)..];

        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {shortCategory}: {message}";
        if (exception is not null)
        {
            line += Environment.NewLine + exception;
        }

        lock (_writeLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

                if (File.Exists(filePath) && new FileInfo(filePath).Length > MaxBytes)
                {
                    // 只留一份历史，够排障用了。
                    File.Move(filePath, filePath + ".1", overwrite: true);
                }

                File.AppendAllText(filePath, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 写不了日志不该让服务本身垮掉。
            }
        }
    }

    public void Dispose()
    {
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
