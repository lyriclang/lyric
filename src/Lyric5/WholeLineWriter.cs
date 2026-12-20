using System.Text;

namespace Lyric5;

/// <summary>
/// A writer that passes on only whole lines. A report is written in pieces — its code, its message,
/// its notes — and the build's status lines come from other threads: each call to a plain writer
/// is whole, the sequence of calls is not, so a status line could land inside a report
/// (<c>error[LYR-PKG0002]     Linking app …</c>). Here each thread's pieces wait for its newline —
/// or its <see cref="Flush()"/>, or a carriage return, which a line drawn over uses — and then go on in
/// one piece.
/// </summary>
public sealed class WholeLineWriter(TextWriter inner) : TextWriter
{
    private readonly Dictionary<int, StringBuilder> _pending = [];
    private readonly object _gate = new();

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value) => Add(value.ToString());

    public override void Write(string? value)
    {
        if (!string.IsNullOrEmpty(value)) Add(value);
    }

    public override void Write(char[] buffer, int index, int count) => Add(new string(buffer, index, count));

    public override void Write(ReadOnlySpan<char> buffer) => Add(buffer.ToString());

    private void Add(string text)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(Environment.CurrentManagedThreadId, out var mine))
                _pending[Environment.CurrentManagedThreadId] = mine = new StringBuilder();
            mine.Append(text);
            // a piece that draws over its line (a carriage return) is whole as it stands
            var drawn = text.Contains('\r');
            if (!drawn && text.LastIndexOf('\n') < 0) return;
            // everything up to the last newline of this thread's pieces, in one write
            var all = mine.ToString();
            var cut = drawn ? all.Length : all.LastIndexOf('\n') + 1;
            inner.Write(all[..cut]);
            mine.Clear().Append(all[cut..]);
        }
    }

    /// <summary>What this thread has written without its newline, now.</summary>
    public override void Flush()
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(Environment.CurrentManagedThreadId, out var mine) && mine.Length > 0)
            {
                inner.Write(mine.ToString());
                mine.Clear();
            }
            inner.Flush();
        }
    }

    /// <summary>What every thread has left unfinished: at the end of a command.</summary>
    public void FlushAll()
    {
        lock (_gate)
        {
            foreach (var mine in _pending.Values.Where(m => m.Length > 0))
            {
                inner.Write(mine.ToString());
                mine.Clear();
            }
            inner.Flush();
        }
    }
}
