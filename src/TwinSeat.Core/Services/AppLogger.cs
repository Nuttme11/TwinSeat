namespace TwinSeat.Core.Services;

/// <summary>
/// Simple thread-safe rolling file + in-memory log sink so the user can inspect real diagnostics in the UI.
/// </summary>
public sealed class AppLogger
{
    private readonly object _lock = new();
    private readonly Queue<string> _recent = new();
    private readonly int _maxMemoryLines;
    private readonly string _logFilePath;

    public AppLogger(string logsDir, int maxMemoryLines = 150)
    {
        _maxMemoryLines = maxMemoryLines;
        Directory.CreateDirectory(logsDir);
        _logFilePath = Path.Combine(logsDir, "twinseat.log");
    }

    public string LogFilePath => _logFilePath;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    public IReadOnlyList<string> GetRecentLines()
    {
        lock (_lock)
            return [.. _recent];
    }

    private void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}";
        lock (_lock)
        {
            _recent.Enqueue(line);
            while (_recent.Count > _maxMemoryLines)
                _recent.Dequeue();

            try
            {
                // Rotate log file if it exceeds 2 MB
                var info = new FileInfo(_logFilePath);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                    File.Move(_logFilePath, _logFilePath + ".old", overwrite: true);

                File.AppendAllText(_logFilePath, line + Environment.NewLine);
            }
            catch
            {
                // Never crash app on log I/O failure
            }
        }
    }
}
