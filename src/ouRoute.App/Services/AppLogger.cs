using System.IO;
using System.Text;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

public sealed class AppLogger
{
    private readonly object _lock = new();
    private readonly Queue<string> _lines = new();
    private const int MaxLines = 600;
    private const long MaxLogFileBytes = 150 * 1024;
    private static readonly string LogFilePath = Path.Combine(AppPaths.DataDir, "diagnostics.log");

    public bool IsEnabled { get; set; }
    public event Action? Updated;

    public void Info(string message) => Append("INFO", message);
    public void Warn(string message) => Append("WARN", message);
    public void Error(string message) => Append("ERR ", message);

    public void Clear()
    {
        lock (_lock)
        {
            _lines.Clear();
            try { if (File.Exists(LogFilePath)) File.Delete(LogFilePath); } catch { }
        }
        Updated?.Invoke();
    }

    private void Append(string level, string message)
    {
        if (!IsEnabled) return;

        string entry = $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}";
        lock (_lock)
        {
            if (_lines.Count >= MaxLines)
                _lines.Dequeue();
            _lines.Enqueue(entry);
            PersistLineLocked(entry);
        }

        Updated?.Invoke();
    }

    private static void PersistLineLocked(string entry)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            if (File.Exists(LogFilePath) && new FileInfo(LogFilePath).Length > MaxLogFileBytes)
            {
                string[] tail = File.ReadAllLines(LogFilePath, Encoding.UTF8);
                int skip = Math.Max(0, tail.Length - 250);
                File.WriteAllLines(LogFilePath, tail.Skip(skip), new UTF8Encoding(false));
            }
            File.AppendAllText(LogFilePath, entry + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { }
    }

    public string GetSnapshotText()
    {
        lock (_lock)
        {
            var sb = new StringBuilder();
            foreach (string line in _lines)
                sb.AppendLine(line);
            return sb.ToString();
        }
    }
}
