using System.Globalization;
using System.Text;

namespace Lyric.Core;

/// <summary>
/// The TOML a manifest is written in (<c>lyric.toml</c>), the subset it uses:
/// tables, arrays of tables and dotted headers; bare, quoted and dotted keys; basic strings with
/// their escapes, literal strings; integers; booleans; arrays and inline tables; comments. What a
/// manifest never holds — floats, dates and times, multi-line strings — is refused with its
/// position, as is what TOML itself refuses: a key defined twice, a table opened twice, a value
/// where a table is needed.
/// </summary>
public static class Toml
{
    /// <summary>The document as its root table.</summary>
    /// <exception cref="TomlException">The text is not TOML, or not the subset.</exception>
    public static TomlTable Parse(string text) => new Reader(text, false).Document();

    /// <summary>The subset with literal multi-line strings (<c>'''…'''</c>, no escapes inside, a line
    /// break right after the opening dropped) — the diagnostic catalog's, whose explanations
    /// and programs run over lines. A manifest still refuses them.</summary>
    public static TomlTable ParseCatalog(string text) => new Reader(text, true).Document();

    private sealed class Reader(string text, bool multiline)
    {
        private int _pos;
        private int _line = 1;
        private int _lineStart;

        private int Column => _pos - _lineStart + 1;
        private char Current => _pos < text.Length ? text[_pos] : '\0';
        private bool AtEnd => _pos >= text.Length;
        private (int Line, int Column) Mark() => (_line, Column);
        private static TomlSpan MakeSpan((int Line, int Column) start, (int Line, int Column) end) =>
            new(start.Line, start.Column, end.Line, end.Column);

        private TomlException Error(string message) => new(_line, Column, message);

        public TomlTable Document()
        {
            var root = new TomlTable { Line = 1, Explicit = true };
            var current = root;
            while (true)
            {
                SkipBlank();
                if (AtEnd) return root;
                if (Current == '[') current = Header(root);
                else KeyValue(current);
                EndOfLine();
            }
        }

        /// <summary><c>[a.b]</c> or <c>[[a.b]]</c>: the table that the key-values below fill.</summary>
        private TomlTable Header(TomlTable root)
        {
            var start = Mark();
            var line = _line;
            _pos++;
            var array = Current == '[';
            if (array) _pos++;
            SkipSpaces();
            var keys = Key();
            SkipSpaces();
            Expect(']');
            if (array) Expect(']');
            var headerSpan = MakeSpan(start, Mark());

            var table = root;
            for (var i = 0; i < keys.Count - 1; i++) table = Descend(table, keys[i].Name, keys[i].Span);
            var last = keys[^1];
            if (array)
            {
                if (!table.TryGet(last.Name, out var existing))
                {
                    existing = new TomlArray { OfTables = true };
                    table.Add(last.Name, existing, last.Span, headerSpan);
                }
                if (existing is not TomlArray { OfTables: true } tables)
                    throw new TomlException(last.Span.Line, last.Span.Column, $"'{string.Join('.', keys.Select(k => k.Name))}' is not an array of tables");
                var element = new TomlTable { Line = line, Span = headerSpan, Explicit = true };
                tables.AddWithSpan(element, headerSpan);
                return element;
            }
            if (table.TryGet(last.Name, out var found))
            {
                if (found is not TomlTable { Inline: false } open || open.Explicit)
                    throw new TomlException(last.Span.Line, last.Span.Column, $"table '{string.Join('.', keys.Select(k => k.Name))}' is defined twice");
                open.Explicit = true;
                open.Span = headerSpan;
                return open;
            }
            var made = new TomlTable { Line = line, Span = headerSpan, Explicit = true };
            table.Add(last.Name, made, last.Span, headerSpan);
            return made;
        }

        /// <summary>The table a dotted header or key passes through: made where it is missing, the
        /// last element where it is an array of tables.</summary>
        private static TomlTable Descend(TomlTable table, string key, TomlSpan keySpan)
        {
            if (!table.TryGet(key, out var next))
            {
                var made = new TomlTable { Line = keySpan.Line, Span = keySpan };
                table.Add(key, made, keySpan, keySpan);
                return made;
            }
            return next switch
            {
                TomlTable { Inline: false } t => t,
                TomlArray { OfTables: true } a when a.Count > 0 => (TomlTable)a[^1],
                _ => throw new TomlException(keySpan.Line, keySpan.Column, $"'{key}' is a value, not a table"),
            };
        }

        private void KeyValue(TomlTable table)
        {
            var keys = Key();
            SkipSpaces();
            Expect('=');
            SkipSpaces();
            var valueStart = Mark();
            var value = Value();
            var valueSpan = MakeSpan(valueStart, Mark());
            for (var i = 0; i < keys.Count - 1; i++) table = Descend(table, keys[i].Name, keys[i].Span);
            var last = keys[^1];
            if (table.Contains(last.Name))
                throw new TomlException(last.Span.Line, last.Span.Column, $"'{string.Join('.', keys.Select(k => k.Name))}' is defined twice");
            table.Add(last.Name, value, last.Span, valueSpan);
        }

        /// <summary>A key: bare or quoted parts joined by dots.</summary>
        private List<(string Name, TomlSpan Span)> Key()
        {
            var parts = new List<(string Name, TomlSpan Span)>();
            while (true)
            {
                SkipSpaces();
                var start = Mark();
                string name;
                if (Current == '"') name = BasicString();
                else if (Current == '\'') name = LiteralString();
                else
                {
                    var offset = _pos;
                    while (!AtEnd && (char.IsAsciiLetterOrDigit(Current) || Current is '_' or '-')) _pos++;
                    if (_pos == offset) throw Error("expected a key");
                    name = text[offset.._pos];
                }
                parts.Add((name, MakeSpan(start, Mark())));
                SkipSpaces();
                if (Current != '.') return parts;
                _pos++;
            }
        }

        private object Value()
        {
            switch (Current)
            {
                case '"':
                    if (text.AsSpan(_pos).StartsWith("\"\"\"")) throw Error("multi-line strings are not part of a manifest");
                    return BasicString();
                case '\'':
                    if (text.AsSpan(_pos).StartsWith("'''"))
                        return multiline ? MultilineLiteral() : throw Error("multi-line strings are not part of a manifest");
                    return LiteralString();
                case '[': return Array();
                case '{': return InlineTable();
            }
            if (text.AsSpan(_pos).StartsWith("true") && !IsBareChar(4)) { _pos += 4; return true; }
            if (text.AsSpan(_pos).StartsWith("false") && !IsBareChar(5)) { _pos += 5; return false; }
            return Integer();
        }

        /// <summary><c>'''…'''</c>: the text as written, its line breaks counted.</summary>
        private string MultilineLiteral()
        {
            _pos += 3;
            if (Current == '\r' && _pos + 1 < text.Length && text[_pos + 1] == '\n') _pos++;
            if (Current == '\n') { _pos++; _line++; _lineStart = _pos; }
            var start = _pos;
            var end = text.IndexOf("'''", _pos, StringComparison.Ordinal);
            if (end < 0) throw Error("a multi-line string is not closed");
            for (var i = _pos; i < end; i++)
                if (text[i] == '\n') { _line++; _lineStart = i + 1; }
            _pos = end + 3;
            return text[start..end].Replace("\r\n", "\n");
        }

        private bool IsBareChar(int offset) =>
            _pos + offset < text.Length && (char.IsAsciiLetterOrDigit(text[_pos + offset]) || text[_pos + offset] is '_' or '-');

        /// <summary>An integer — decimal with an optional sign, or <c>0x</c>/<c>0o</c>/<c>0b</c> without
        /// one; underscores only between digits.</summary>
        private long Integer()
        {
            var start = _pos;
            var column = Column;
            while (!AtEnd && (char.IsAsciiLetterOrDigit(Current) || Current is '_' or '+' or '-' or '.' or ':')) _pos++;
            var raw = text[start.._pos];
            if (raw.Length == 0) throw new TomlException(_line, column, "expected a value");

            var sign = raw[0] is '+' or '-' ? raw[..1] : "";
            var body = raw[sign.Length..];
            var radix = body.Length > 2 && body[0] == '0' && body[1] is 'x' or 'o' or 'b'
                ? body[1] switch { 'x' => 16, 'o' => 8, _ => 2 }
                : 10;
            var digits = radix == 10 ? body : body[2..];
            if (radix == 10 && (raw.Contains('.') || raw.Contains(':') || body.Contains('-')
                                || digits.Contains('e') || digits.Contains('E') || body is "inf" or "nan"))
                throw new TomlException(_line, column, $"'{raw}': floats, dates and times are not part of a manifest");

            var wellFormed = digits.Length > 0 && digits[0] != '_' && digits[^1] != '_' && !digits.Contains("__")
                             && (radix == 10 || sign.Length == 0)
                             && (radix != 10 || digits.Length == 1 || digits[0] != '0');
            var clean = digits.Replace("_", "");
            try
            {
                if (!wellFormed) throw new FormatException();
                var value = radix == 10
                    ? long.Parse(sign + clean, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
                    : System.Convert.ToInt64(clean, radix);
                return value;
            }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
            {
                throw new TomlException(_line, column, $"'{raw}' is not a value");
            }
        }

        private string BasicString()
        {
            _pos++;
            var result = new StringBuilder();
            while (true)
            {
                if (AtEnd || Current == '\n') throw Error("a string is not closed");
                var c = Current;
                _pos++;
                if (c == '"') return result.ToString();
                if (c != '\\') { result.Append(c); continue; }
                var escape = Current;
                _pos++;
                switch (escape)
                {
                    case '"': result.Append('"'); break;
                    case '\\': result.Append('\\'); break;
                    case 'n': result.Append('\n'); break;
                    case 't': result.Append('\t'); break;
                    case 'r': result.Append('\r'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'u': result.Append(Unicode(4)); break;
                    case 'U': result.Append(Unicode(8)); break;
                    default: throw Error($"'\\{escape}' is no escape");
                }
            }
        }

        private string Unicode(int length)
        {
            if (_pos + length > text.Length) throw Error("a unicode escape is cut short");
            var hex = text.Substring(_pos, length);
            if (!int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                || code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
                throw Error($"'{hex}' is no unicode scalar");
            _pos += length;
            return char.ConvertFromUtf32(code);
        }

        private string LiteralString()
        {
            _pos++;
            var start = _pos;
            while (!AtEnd && Current != '\'' && Current != '\n') _pos++;
            if (Current != '\'') throw Error("a string is not closed");
            var value = text[start.._pos];
            _pos++;
            return value;
        }

        private TomlArray Array()
        {
            _pos++;
            var array = new TomlArray();
            while (true)
            {
                SkipBlank();
                if (Current == ']') { _pos++; return array; }
                var start = Mark();
                var item = Value();
                array.AddWithSpan(item, MakeSpan(start, Mark()));
                SkipBlank();
                if (Current == ',') { _pos++; continue; }
                if (Current == ']') { _pos++; return array; }
                throw Error("expected ',' or ']' in an array");
            }
        }

        private TomlTable InlineTable()
        {
            var start = Mark();
            var line = _line;
            _pos++;
            var table = new TomlTable { Line = line, Explicit = true, Inline = true };
            SkipSpaces();
            if (Current == '}') { _pos++; table.Span = MakeSpan(start, Mark()); return table; }
            while (true)
            {
                SkipSpaces();
                var keys = Key();
                SkipSpaces();
                Expect('=');
                SkipSpaces();
                var valStart = Mark();
                var value = Value();
                var valSpan = MakeSpan(valStart, Mark());
                var target = table;
                for (var i = 0; i < keys.Count - 1; i++) target = Descend(target, keys[i].Name, keys[i].Span);
                var last = keys[^1];
                if (target.Contains(last.Name))
                    throw new TomlException(last.Span.Line, last.Span.Column, $"'{string.Join('.', keys.Select(k => k.Name))}' is defined twice");
                target.Add(last.Name, value, last.Span, valSpan);
                SkipSpaces();
                if (Current == ',') { _pos++; continue; }
                if (Current == '}') { _pos++; table.Span = MakeSpan(start, Mark()); return table; }
                throw Error("expected ',' or '}' in an inline table");
            }
        }

        private void Expect(char c)
        {
            if (Current != c) throw Error($"expected '{c}'");
            _pos++;
        }

        private void SkipSpaces()
        {
            while (Current is ' ' or '\t') _pos++;
        }

        /// <summary>Spaces, comments and line ends: between lines and inside an array.</summary>
        private void SkipBlank()
        {
            while (!AtEnd)
            {
                if (Current is ' ' or '\t' or '\r') { _pos++; continue; }
                if (Current == '\n') { NewLine(); continue; }
                if (Current == '#') { while (!AtEnd && Current != '\n') _pos++; continue; }
                return;
            }
        }

        private void EndOfLine()
        {
            SkipSpaces();
            if (Current == '#') while (!AtEnd && Current != '\n') _pos++;
            if (Current == '\r') _pos++;
            if (AtEnd) return;
            if (Current != '\n') throw Error("expected the end of the line");
            NewLine();
        }

        private void NewLine()
        {
            _pos++;
            _line++;
            _lineStart = _pos;
        }
    }
}

/// <summary>1-based line and column range in a TOML document.</summary>
public readonly record struct TomlSpan(int Line, int Column, int EndLine, int EndColumn);

/// <summary>A TOML table: its keys in the order they were written, each a <see cref="string"/>, a
/// <see cref="long"/>, a <see cref="bool"/>, a <see cref="TomlArray"/> or a table.</summary>
public sealed class TomlTable
{
    private readonly List<string> _order = new();
    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TomlSpan> _keySpans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TomlSpan> _valueSpans = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Keys => _order;

    /// <summary>The line the table was opened on, for a diagnostic about it.</summary>
    public int Line { get; init; }

    /// <summary>The source span of the table header or inline table.</summary>
    public TomlSpan Span { get; internal set; }

    /// <summary>Opened by a header or written inline, rather than implied by a dotted key.</summary>
    internal bool Explicit { get; set; }

    internal bool Inline { get; init; }

    public bool TryGet(string key, out object value) => _values.TryGetValue(key, out value!);

    public bool TryGetKeySpan(string key, out TomlSpan span) => _keySpans.TryGetValue(key, out span);

    public bool TryGetValueSpan(string key, out TomlSpan span) => _valueSpans.TryGetValue(key, out span);

    public bool Contains(string key) => _values.ContainsKey(key);

    internal void Add(string key, object value, TomlSpan keySpan = default, TomlSpan valueSpan = default)
    {
        _order.Add(key);
        _values[key] = value;
        if (keySpan != default) _keySpans[key] = keySpan;
        if (valueSpan != default) _valueSpans[key] = valueSpan;
    }
}

/// <summary>A TOML array; <see cref="OfTables"/> when <c>[[…]]</c> headers made it.</summary>
public sealed class TomlArray : List<object>
{
    private readonly List<TomlSpan> _itemSpans = new();

    public bool OfTables { get; init; }

    public TomlSpan ItemSpan(int index) =>
        index >= 0 && index < _itemSpans.Count ? _itemSpans[index] : default;

    internal void AddWithSpan(object value, TomlSpan span)
    {
        Add(value);
        _itemSpans.Add(span);
    }
}

/// <summary>Text that is not TOML — or not the subset a manifest uses — at a line and column.</summary>
public sealed class TomlException(int line, int column, string message) : Exception(message)
{
    public int Line { get; } = line;
    public int Column { get; } = column;
}
