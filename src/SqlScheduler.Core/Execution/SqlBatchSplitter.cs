using System.Text;
using System.Text.RegularExpressions;

namespace SqlScheduler.Core.Execution;

/// <summary>One batch of a script: the text between GO lines, how many times to run it (GO 5), and the script line it starts on.</summary>
public sealed record SqlBatch(string Text, int Repeat, int StartLine);

/// <summary>
/// Splits a script on GO the way sqlcmd / SSMS do: GO must be alone on its line (optionally followed by a repeat count and a -- comment),
/// and is not a separator inside a /* block comment */ or a quoted string. Everything else is sent to the server untouched.
/// </summary>
public static class SqlBatchSplitter
{
    private static readonly Regex GoLine = new(@"^\s*GO(?:\s+(\d{1,6}))?\s*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<SqlBatch> Split(string script)
    {
        var batches = new List<SqlBatch>();
        var current = new StringBuilder();
        var startLine = 1;
        var blockDepth = 0;
        char quote = '\0';                 // ' or " while inside a string / quoted identifier
        var lineNo = 0;

        foreach (var raw in script.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            lineNo++;
            if (blockDepth == 0 && quote == '\0')
            {
                var m = GoLine.Match(raw);
                if (m.Success)
                {
                    Flush(batches, current, m.Groups[1].Success ? Math.Clamp(int.Parse(m.Groups[1].Value), 1, 100000) : 1, startLine);
                    current.Clear();
                    startLine = lineNo + 1;
                    continue;
                }
            }

            if (current.Length == 0) startLine = lineNo;
            current.Append(raw).Append('\n');

            // advance the lexical state over this line
            for (var i = 0; i < raw.Length; i++)
            {
                var c = raw[i];
                var next = i + 1 < raw.Length ? raw[i + 1] : '\0';
                if (quote != '\0')
                {
                    var endCh = quote == '[' ? ']' : quote;
                    if (c == endCh) { if (next == endCh) i++; else quote = '\0'; }
                }
                else if (blockDepth > 0)
                {
                    if (c == '/' && next == '*') { blockDepth++; i++; }
                    else if (c == '*' && next == '/') { blockDepth--; i++; }
                }
                else if (c == '-' && next == '-') break;                  // rest of the line is a comment
                else if (c == '/' && next == '*') { blockDepth++; i++; }
                else if (c == '\'' || c == '"' || c == '[') quote = c;
            }
        }
        Flush(batches, current, 1, startLine);
        return batches;
    }

    private static void Flush(List<SqlBatch> batches, StringBuilder text, int repeat, int startLine)
    {
        var s = text.ToString();
        if (IsBlank(s)) return;
        batches.Add(new SqlBatch(s, repeat, startLine));
    }

    /// <summary>True when the text holds nothing but whitespace and comments (the server rejects such a batch as an empty query on some versions).</summary>
    private static bool IsBlank(string s)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i]; var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (depth > 0) { if (c == '/' && next == '*') { depth++; i++; } else if (c == '*' && next == '/') { depth--; i++; } continue; }
            if (char.IsWhiteSpace(c)) continue;
            if (c == '/' && next == '*') { depth++; i++; continue; }
            if (c == '-' && next == '-') { while (i < s.Length && s[i] != '\n') i++; continue; }
            return false;
        }
        return true;
    }
}
