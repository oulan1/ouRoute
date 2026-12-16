using System.Text;

namespace ouRoute.App.Services;

public sealed class AppLogger
{
    private readonly object _lock = new();
    private readonly Queue<string> _lines = new();
    private const int MaxLines = 600;

    public bool IsEnabled { get; set; }
    public event Action? Updated;

    public void Info(string message) => Append("INFO", message);
    public void Warn(string message) => Append("WARN", message);
    public void Error(string message) => Append("ERR ", message);

    public void Clear()
    {
        lock (_lock) { _lines.Clear(); }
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
        }

        Updated?.Invoke();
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
