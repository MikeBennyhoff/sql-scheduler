using System.Text;

namespace SqlScheduler.Core.Execution;

/// <summary>
/// Bounded stdout/stderr accumulator. A runaway job (infinite log loop) must not blow up
/// JobHistory.Output — caps at <see cref="MaxChars"/> and marks the truncation explicitly
/// rather than silently dropping the tail.
/// </summary>
public sealed class OutputCapture
{
    public const int MaxChars = 32_000;

    private readonly StringBuilder _sb = new();
    private bool _truncated;

    public void Append(string? line)
    {
        if (string.IsNullOrEmpty(line) || _truncated) return;

        if (_sb.Length + line.Length > MaxChars)
        {
            _sb.Append(line, 0, Math.Max(0, MaxChars - _sb.Length));
            _sb.Append("\n… [output truncated]");
            _truncated = true;
            return;
        }
        _sb.Append(line);
    }

    public override string ToString() => _sb.ToString();
}
