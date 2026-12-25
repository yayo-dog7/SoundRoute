using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace SoundRoute.Services;

/// <summary>
/// Simple local file logger under %APPDATA%\SoundRoute\logs\. No network/telemetry.
///
/// Phase 5.18: writes are queued to a dedicated background thread.
/// The old implementation ran Directory.CreateDirectory +
/// File.AppendAllText synchronously on the caller's thread under a
/// global lock, so every log line during a device switch (UI thread,
/// COM notification callbacks, session scans) serialized
/// behind file I/O and added directly to switch latency. Callers now
/// only enqueue a formatted string; the writer appends batches and
/// flushes after each batch, so lines still reach disk promptly.
/// </summary>
public sealed class LocalLogger
{
    private readonly string _logDir;
    private readonly BlockingCollection<string> _queue = new();
    private readonly Thread _writerThread;

    public LocalLogger()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _logDir = Path.Combine(appData, "SoundRoute", "logs");
        try
        {
            Directory.CreateDirectory(_logDir);
        }
        catch
        {
            // Logging must never crash the application.
        }

        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "SoundRoute.Logger",
            Priority = ThreadPriority.BelowNormal
        };
        _writerThread.Start();
    }

    public string CurrentLogPath =>
        Path.Combine(_logDir, $"soundroute_{DateTime.Now:yyyyMMdd}.log");

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message) => Write("WARN", message, null);

    public void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private void Write(string level, string message, Exception? ex)
    {
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        sb.Append(" [").Append(level).Append("] ");
        sb.Append(message);
        if (ex != null)
        {
            sb.AppendLine();
            sb.Append(ex);
        }
        sb.AppendLine();

        try
        {
            _queue.Add(sb.ToString());
        }
        catch
        {
            // Suppress queue errors during logging.
        }
    }

    private void WriterLoop()
    {
        StreamWriter? writer = null;
        string? writerPath = null;
        try
        {
            foreach (var first in _queue.GetConsumingEnumerable())
            {
                try
                {
                    var path = CurrentLogPath;
                    if (writer == null || !string.Equals(writerPath, path, StringComparison.Ordinal))
                    {
                        writer?.Dispose();
                        Directory.CreateDirectory(_logDir);
                        writer = new StreamWriter(
                            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read),
                            Encoding.UTF8);
                        writerPath = path;
                    }

                    writer.Write(first);
                    // Drain whatever else is already queued into the
                    // same flush (a switch emits a burst of lines).
                    while (_queue.TryTake(out var next))
                        writer.Write(next);
                    writer.Flush();
                }
                catch
                {
                    // Suppress I/O errors during logging; reopen next time.
                    try { writer?.Dispose(); } catch { }
                    writer = null;
                    writerPath = null;
                }
            }
        }
        catch
        {
            // Background writer must never take the app down.
        }
        finally
        {
            try { writer?.Dispose(); } catch { }
        }
    }
}
