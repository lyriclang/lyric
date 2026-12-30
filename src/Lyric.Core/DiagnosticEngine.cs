using System.Text;
using Lyric.Core.Rendering;

namespace Lyric.Core;

public sealed class DiagnosticEngine(SourceManager sourceManager)
{
    private readonly SourceManager _sourceManager = sourceManager ?? throw new ArgumentNullException(nameof(sourceManager));
    
    private readonly List<Diagnostic> _diagnostics = new();
    // the homes of each diagnostic, in step with the list: the modules whose check said it (a diagnostic two modules say, at one place with
    // one text, is kept once and has both); <see cref="NoHome"/> where something said it outside any module's check
    private readonly List<List<string>> _homes = new();
    private readonly List<string?> _layers = new();
    private const string NoHome = "";

    /// <summary>Names the module whose check is reporting now (the checker sets it); a diagnostic is kept with its home, so that a module
    /// checked again can take back what it said (<see cref="TakeBack"/>).</summary>
    public Func<string?>? HomeOf { get; set; }

    /// <summary>What the next reports belong to, as a pass of its own (the warnings): a pass that is run or left out as a whole can take
    /// back all it said (<see cref="TakeBackLayer"/>).</summary>
    public string? Layer { get; set; }

    /// <summary>Takes back everything said under <paramref name="layer"/>, whichever module said it. Says how many went.</summary>
    public int TakeBackLayer(string layer)
    {
        var taken = 0;
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
            if (_layers[i] == layer) { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); taken++; }
        return taken;
    }

    /// <summary>Takes back what was said under <paramref name="layer"/> by one of <paramref name="homes"/>: the modules a pass is said again for.</summary>
    public int TakeBackLayerFor(string layer, IReadOnlySet<string> homes)
    {
        var taken = 0;
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
            if (_layers[i] == layer && _homes[i].Any(homes.Contains)) { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); taken++; }
        return taken;
    }

    /// <summary>When set, what is reported is kept only if its home is one of these: a pass that runs over the whole program says again what
    /// it said of some modules, and what it says of the others is what stands.</summary>
    public IReadOnlySet<string>? OnlyHomes { get; set; }

    /// <summary>Takes back what was said under <paramref name="layer"/> at a place of <paramref name="file"/>: what an edit of the file moved.</summary>
    public int TakeBackLayerIn(string layer, FileId file)
    {
        var taken = 0;
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
            if (_layers[i] == layer && _diagnostics[i].Span.File == file) { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); taken++; }
        return taken;
    }

    /// <summary>What was said under some layers, taken out of the engine (<see cref="Detach"/>) so that a check that takes back what a module said
    /// cannot take it, and put back by <see cref="Reattach"/>.</summary>
    public sealed class Detached
    {
        internal readonly List<(Diagnostic Diagnostic, List<string> Homes, string? Layer)> Entries = [];

        /// <summary>What an edit of <paramref name="file"/> does to them: the text from <paramref name="start"/> to <paramref name="oldEnd"/> was
        /// replaced by one longer by <paramref name="delta"/>. A message with a place in that stretch goes (it is said again); one with its places
        /// before it stays, and one with places after it stays moved by <paramref name="delta"/> — the span, the places of its labels and notes, the
        /// text range of a fix — so that what was said does not vanish while it is said again. Says how many went.</summary>
        public int Move(FileId file, int start, int oldEnd, int delta)
        {
            var gone = 0;
            bool Hit(Span s) => s.File == file && s.Start <= oldEnd && s.End >= start;
            Span Shift(Span s) => s.File == file && s.Start > oldEnd ? new Span(s.File, s.Start + delta, s.End + delta) : s;
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                var (d, homes, layer) = Entries[i];
                var hit = Hit(d.Span)
                    || (d.Labels?.Any(l => Hit(l.Span)) ?? false)
                    || (d.Notes?.Any(n => Hit(n.Location) || (n.Fix is { } f && Hit(f.Span))) ?? false);
                if (hit) { Entries.RemoveAt(i); gone++; continue; }
                var moved = d with
                {
                    Span = Shift(d.Span),
                    Notes = d.Notes?.Select(n => n with { Location = Shift(n.Location), Fix = n.Fix is { } f ? f with { Span = Shift(f.Span) } : null }).ToList(),
                };
                Entries[i] = (moved with { Labels = d.Labels?.Select(l => l with { Span = Shift(l.Span) }).ToList() }, homes, layer);
            }
            return gone;
        }
    }

    /// <summary>Takes out of the engine what was said under <paramref name="layers"/>.</summary>
    public Detached Detach(IReadOnlyCollection<string> layers)
    {
        var detached = new Detached();
        for (var i = 0; i < _diagnostics.Count; i++)
        {
            if (_layers[i] is not { } layer || !layers.Contains(layer)) continue;
            detached.Entries.Add((_diagnostics[i], _homes[i], layer));
            _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); i--;
        }
        return detached;
    }

    /// <summary>Puts back what <see cref="Detach"/> took out, and was moved.</summary>
    public void Reattach(Detached detached)
    {
        foreach (var (d, homes, layer) in detached.Entries)
        {
            if (_diagnostics.Any(x => Same(x, d))) continue;
            _diagnostics.Add(d); _homes.Add(homes); _layers.Add(layer);
        }
    }

    /// <summary>An engine that says what this one says now and is its own from here on: a pass that reads a program that is not changed meanwhile
    /// says what it says into the copy, and <see cref="Adopt"/> gives it back.</summary>
    public DiagnosticEngine Fork()
    {
        var copy = new DiagnosticEngine(_sourceManager) { HomeOf = HomeOf, HomeFor = HomeFor, Layer = Layer };
        copy._diagnostics.AddRange(_diagnostics);
        foreach (var homes in _homes) copy._homes.Add([.. homes]);
        copy._layers.AddRange(_layers);
        copy._unparsed.AddRange(_unparsed);
        return copy;
    }

    /// <summary>Takes what <paramref name="from"/>, a <see cref="Fork"/> of this engine, says now in place of what this one says.</summary>
    public void Adopt(DiagnosticEngine from)
    {
        _diagnostics.Clear(); _homes.Clear(); _layers.Clear();
        _diagnostics.AddRange(from._diagnostics);
        foreach (var homes in from._homes) _homes.Add([.. homes]);
        _layers.AddRange(from._layers);
    }

    /// <summary>The module a diagnostic belongs to where no check is running: the passes that read the whole program after the check
    /// (the rules, the thrown types, the warnings) say what they say about a place, and the place is a module's.</summary>
    public Func<Span, string?>? HomeFor { get; set; }

    /// <summary>Takes back what the check of <paramref name="module"/> said: a diagnostic goes when no other module's check said it too
    /// and nothing outside a module's check did (the parser's, the resolver's); what other modules' checks said stays. Says how many went.</summary>
    public int TakeBack(string module)
    {
        var taken = 0;
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
            if (_homes[i].Remove(module) && _homes[i].Count == 0) { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); taken++; }
        return taken;
    }

    /// <summary>The layer the diagnostic at <paramref name="index"/> was said under, <c>null</c> where it was said under none.</summary>
    public string? LayerAt(int index) => _layers[index];

    /// <summary>The first module whose check said the diagnostic at <paramref name="index"/>, <c>null</c> where no module's did.</summary>
    public string? HomeAt(int index) => _homes[index].FirstOrDefault(h => h != NoHome);

    /// <summary>The modules whose checks said something that points into <paramref name="file"/> from another file — a label, a note —
    /// and so says what stood there: a module that was edited moves its lines, and what points at them has to be said again.</summary>
    public IReadOnlyCollection<string> HomesPointingInto(FileId file)
    {
        var homes = new SortedSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _diagnostics.Count; i++)
        {
            var d = _diagnostics[i];
            if (d.Span.File == file) continue;
            var points = (d.Labels ?? []).Any(l => l.Span.File == file) || (d.Notes ?? []).Any(n => n.Location.File == file);
            if (points) foreach (var h in _homes[i]) if (h != NoHome) homes.Add(h);
        }
        return homes;
    }

    /// <summary>Every module whose check said the diagnostic at <paramref name="index"/>.</summary>
    public IReadOnlyList<string> HomesAt(int index) => _homes[index].Where(h => h != NoHome).ToList();
    
    public int Count => Diagnostics.Count;
    public int ErrorCount => Diagnostics.Count(d => d.Severity == Severity.Error);
    public int WarningCount => Diagnostics.Count(d => d.Severity == Severity.Warning);
    public bool HasErrors => ErrorCount > 0;
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

    public void Report(string code, Severity severity, Span span, string message)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(message);
        Report(new Diagnostic(code, severity, span, message));
    }

    /// <summary>Reports with secondary remarks, in telling order.</summary>
    public void Report(string code, Severity severity, Span span, string message,
        params DiagnosticNote[] notes)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(message);
        Report(new Diagnostic(code, severity, span, message, notes));
    }

    public void Report(Diagnostic diagnostic)
    {
        if (_muted > 0)
        {
            // A probe counts the errors of ITS level only: a speculative check nested inside it
            // (overload resolution) refuses candidates on purpose, and those are not failures
            // of what the probe asks about.
            if (diagnostic.Severity == Severity.Error && _probe is { } probe && _muted == probe.Level) probe.Errors++;
            return;
        }
        // What follows from a declaration the parser could not read is not said:
        // its parts are what the recovery left, and an error about them is an error about the
        // recovery. The parser's own errors stay.
        if (InUnparsed(diagnostic)) return;
        if (_within.Count > 0)
        {
            if (diagnostic.Severity is not Severity.Error) return;
            var rounds = new List<DiagnosticNote>();
            if (diagnostic.Notes is { } own) rounds.AddRange(own);
            for (var i = _within.Count - 1; i >= 0; i--) rounds.Add(_within[i].Note);
            // A scope with a place of its own (spec 05 §14 rule 6): the error is said there —
            // the conformer's entry — and where it arose becomes a note.
            var primary = _within.LastOrDefault(w => w.Primary is not null).Primary;
            if (primary is { } at && at.File != diagnostic.Span.File)
            {
                rounds.Insert(0, new DiagnosticNote(diagnostic.Span, "where the default says it"));
                diagnostic = diagnostic with { Span = at, Notes = rounds };
            }
            else diagnostic = diagnostic with { Notes = rounds };
            if (_within.LastOrDefault(w => w.Recode is not null).Recode is { } recode) diagnostic = recode(diagnostic);
        }
        if (_sourceManager.OriginOf(diagnostic.Span.File) is not null)
        {
            // Nobody wrote a synthesized file, so a hint or warning about its style is nobody's
            // to act on, and an error in it is the WRITTEN declaration's: a field whose type
            // carries no Equatable, say. The error moves to the node that asked for the
            // synthesis, named, and the line it stood on comes along so the field can be found,
            // then the origin's own notes (the quote a macro's expansion came from). A
            // node that asked for a synthesis may itself stand in a synthesized file - a site a
            // macro's result holds -, so the move repeats until the error stands where someone
            // wrote, the chain innermost first; the diagnostic's own notes close.
            if (diagnostic.Severity is not Severity.Error) return;
            var chain = new List<DiagnosticNote>();
            while (_sourceManager.OriginOf(diagnostic.Span.File) is { } origin)
            {
                var line = _sourceManager.LocateStart(diagnostic.Span).Line;
                chain.Add(new($"synthesized as: {_sourceManager.GetLineText(diagnostic.Span.File, line).Trim()}"));
                if (origin.Notes is { } carried) chain.AddRange(carried);
                diagnostic = diagnostic with { Span = origin.At, Message = $"{origin.Label}: {diagnostic.Message}" };
            }
            if (diagnostic.Notes is { } own) chain.AddRange(own);
            diagnostic = diagnostic with { Notes = chain };
        }
        // The same thing said twice at one place is said once: a macro that splices an argument
        // twice checks the written node twice, and its one mistake is one.
        // (and the module that says it now is one more that does)
        var home = HomeOf?.Invoke() ?? HomeFor?.Invoke(diagnostic.Span) ?? NoHome;
        if (OnlyHomes is { } only && !only.Contains(home)) return;
        var said = _diagnostics.FindIndex(d => Same(d, diagnostic));
        if (said >= 0)
        {
            if (!_homes[said].Contains(home)) _homes[said].Add(home);
            return;
        }
        _diagnostics.Add(diagnostic);
        _homes.Add([home]);
        _layers.Add(Layer);
    }

    private static bool Same(Diagnostic a, Diagnostic b) => a.Equals(b);

    private readonly List<Span> _unparsed = [];

    /// <summary>Marks <paramref name="declaration"/> as one the parser could not read whole: from
    /// now on only lexer and parser findings are said inside it.</summary>
    public void MarkUnparsed(Span declaration) => _unparsed.Add(declaration);

    /// <summary>The declarations the parser could not read whole, in all files.</summary>
    public IReadOnlyList<Span> UnparsedSpans => _unparsed;

    /// <summary>The declarations of <paramref name="file"/> the parser could not read are now <paramref name="spans"/>: the file was read again.</summary>
    public void ReplaceUnparsed(FileId file, IEnumerable<Span> spans)
    {
        _unparsed.RemoveAll(u => u.File == file);
        _unparsed.AddRange(spans.Where(s => s.File == file));
    }

    /// <summary>Takes back what the reader said of <paramref name="file"/> (lexer and parser findings), whoever kept it. Says how many went.</summary>
    public int TakeBackReader(FileId file)
    {
        var taken = 0;
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
            if (_diagnostics[i].Span.File == file && IsReaderCode(_diagnostics[i].Code)) { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); taken++; }
        return taken;
    }

    public static bool IsReaderCode(string code) =>
        code.StartsWith("LYR-PAR", StringComparison.Ordinal) || code.StartsWith("LYR-LEX", StringComparison.Ordinal);

    /// <summary>Whether <paramref name="span"/> lies in a declaration the parser could not read.</summary>
    public bool IsUnparsed(Span span) =>
        _unparsed.Any(u => u.File == span.File && span.Start >= u.Start && span.Start < Math.Max(u.End, u.Start + 1));

    private bool InUnparsed(Diagnostic diagnostic) =>
        _unparsed.Count > 0
        && !diagnostic.Code.StartsWith("LYR-PAR", StringComparison.Ordinal)
        && !diagnostic.Code.StartsWith("LYR-LEX", StringComparison.Ordinal)
        && IsUnparsed(diagnostic.Span);

    private readonly List<(DiagnosticNote Note, Span? Primary, Func<Diagnostic, Diagnostic>? Recode)> _within = [];

    /// <summary>
    /// While the scope lasts, an error is said with where it was set in place: a body checked
    /// once per round or per conformer reports at the line written once, and the note
    /// names the round. A warning or a hint the written body has had already is not said again.
    /// </summary>
    public IDisposable Within(DiagnosticNote where, Span? primary = null, Func<Diagnostic, Diagnostic>? recode = null)
    {
        _within.Add((where, primary, recode));
        return new WithinScope(this);
    }

    private sealed class WithinScope(DiagnosticEngine owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner._within.RemoveAt(owner._within.Count - 1);
        }
    }

    /// <summary>Adds <paramref name="note"/> to the first diagnostic reported since the count was
    /// <paramref name="from"/> that <paramref name="which"/> takes: what the reporter could not see —
    /// the expression around a failed lookup — said by the caller that can.</summary>
    public void AddNote(int from, Func<Diagnostic, bool> which, DiagnosticNote note)
    {
        for (var i = from; i < _diagnostics.Count; i++)
            if (which(_diagnostics[i]))
            {
                var d = _diagnostics[i];
                _diagnostics[i] = d with { Notes = [.. d.Notes ?? [], note] };
                return;
            }
    }

    /// <summary>Takes back the warnings, notes and hints <paramref name="allowed"/> says yes to
    /// (<c>@Allow</c>, <c>[lints] allow</c>); an error stays.</summary>
    public void Suppress(Func<Diagnostic, bool> allowed)
    {
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
            if (_diagnostics[i].Severity != Severity.Error && allowed(_diagnostics[i])) { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); }
    }

    /// <summary>Puts each warning, note and hint through <paramref name="revise"/> (spec 16 §5: a
    /// lint's level): <c>null</c> takes it back, another diagnostic stands in its place — a denied
    /// lint becomes an error. An error stays as it is.</summary>
    public void Revise(Func<Diagnostic, Diagnostic?> revise)
    {
        for (var i = _diagnostics.Count - 1; i >= 0; i--)
        {
            if (_diagnostics[i].Severity == Severity.Error) continue;
            if (revise(_diagnostics[i]) is { } kept) _diagnostics[i] = kept;
            else { _diagnostics.RemoveAt(i); _homes.RemoveAt(i); _layers.RemoveAt(i); }
        }
    }

    private int _muted;

    /// <summary>Whether what is reported now is dropped: a speculative check or a probe is open.</summary>
    public bool IsMuted => _muted > 0;

    /// <summary>
    /// Stops recording until the returned scope is disposed. For a SPECULATIVE check — one whose
    /// question is "would this fit", asked so that something else can be decided.
    ///
    /// <para>Overload resolution is the case it exists for: the argument types have to be known
    /// before a candidate can be chosen, and typing them against the wrong candidate would report
    /// mismatches the program does not have. The chosen candidate is checked again afterwards,
    /// for real, and reports what it finds.</para>
    ///
    /// <para>Nested scopes count, so a speculative check inside a speculative check stays quiet
    /// until both are done.</para>
    /// </summary>
    public IDisposable Mute()
    {
        _muted++;
        return new MuteScope(this);
    }

    private ProbeScope? _probe;

    /// <summary>
    /// Mutes, and COUNTS the errors that would have been reported, for a check whose question is
    /// "does this hold at all": an implicit synthesis is kept where its body checks and
    /// withdrawn where it does not, and nobody is told either way. One probe at a time.
    /// </summary>
    public ProbeScope Probe()
    {
        if (_probe is not null) throw new InvalidOperationException("a probe is already open");
        _muted++;
        return _probe = new ProbeScope(this, _muted);
    }

    public sealed class ProbeScope(DiagnosticEngine owner, int level) : IDisposable
    {
        internal int Level { get; } = level;
        public int Errors { get; internal set; }
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner._muted--;
            owner._probe = null;
        }
    }

    private sealed class MuteScope(DiagnosticEngine owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner._muted--;
        }
    }

    /// <summary>What <see cref="SortedSnapshot"/> says with what <paramref name="aside"/> holds put back, as <see cref="Reattach"/> would, without
    /// putting it back: what an editor says before the check is done.</summary>
    public IReadOnlyList<Diagnostic> SortedSnapshotWith(Detached aside)
    {
        var copy = new List<Diagnostic>(Diagnostics);
        foreach (var (d, _, _) in aside.Entries)
            if (!copy.Any(x => Same(x, d))) copy.Add(d);
        copy.Sort(new DiagnosticsComparer());
        return copy;
    }

    public IReadOnlyList<Diagnostic> SortedSnapshot()
    {
        var copy = new List<Diagnostic>(Diagnostics);
        copy.Sort(new DiagnosticsComparer());
        return copy;
    }

    /// <summary>
    /// A string as it may be written to a terminal: every control character replaced by ONE visible
    /// stand-in.
    ///
    /// <para>A diagnostic quotes what the program wrote — the offending source line, a string
    /// literal inside a message, a file path. All three are attacker-controlled when the source is,
    /// and all three went to stderr raw: a literal holding <c>ESC ] 0 ; … BEL</c> retitled the
    /// reader's terminal, and <c>ESC [ 31 m</c> recoloured everything after it. Compiling a file is
    /// not consenting to let it drive the terminal.</para>
    ///
    /// <para>ONE character out for one character in, deliberately. The caret line below counts
    /// columns in the original text, so an escape expanded to <c>\x1b</c> would slide the caret off
    /// its target — the diagnostic would stop lying about the terminal and start lying about the
    /// position. The Control Pictures block (U+2400…) names the character it replaces without
    /// costing a column; C1 and anything else unprintable become U+FFFD, which claims nothing.</para>
    ///
    /// <para>Tab is left alone: it drives no terminal and the alignment it produces is the one the
    /// file asked for.</para>
    /// </summary>
    public static string Printable(string text)
    {
        var needs = false;
        foreach (var c in text)
            if (IsControl(c)) { needs = true; break; }
        if (!needs) return text;

        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            sb.Append(!IsControl(c) ? c
                : c < 0x20 ? (char)(0x2400 + c)   // the Control Pictures glyph for that very code
                : c == 0x7F ? '␡'            // the one for DEL, which has no arithmetic form
                : '�');                      // C1 and the rest: something was here
        return sb.ToString();

        static bool IsControl(char c) => c != '\t' && (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F));
    }

    /// <summary>
    /// <see cref="Printable"/>, line by line: a message's line breaks stay breaks — what a C
    /// compiler or a linker wrote is quoted in <c>LYR-BLD0001</c> as the lines it wrote, not as one
    /// line of <c>␊</c> — and <c>\r\n</c> is one. A message has no caret to keep in step; every other
    /// control character is replaced as <see cref="Printable"/> replaces it.
    /// </summary>
    public static string PrintableLines(string text) =>
        text.Contains('\n') ? string.Join('\n', text.Replace("\r\n", "\n").Split('\n').Select(Printable)) : Printable(text);

    private readonly HashSet<Diagnostic> _rendered = [];
    private int _shownErrors;

    /// <summary>A finding as another compilation of the same file knows it: its file by path, not
    /// by the id this engine's sources gave it.</summary>
    private string KeyOf(Diagnostic diagnostic) =>
        string.Join('\u0001', diagnostic.Code,
            diagnostic.Span.File.IsValid ? _sourceManager.GetPath(diagnostic.Span.File) : "",
            diagnostic.Span.Start, diagnostic.Span.End, diagnostic.Message);

    /// <summary>The warnings <see cref="RenderText(TextWriter, RenderStyle)"/> would say that
    /// neither this engine nor another compilation of the command has said: what a build's last
    /// line counts.</summary>
    public int UnsaidWarnings(RenderStyle style) =>
        Diagnostics.Count(d => d.Severity == Severity.Warning && !_rendered.Contains(d)
                               && !(style.Said?.Said(KeyOf(d)) ?? false));

    /// <summary>Renders, in <see cref="RenderStyle.Current"/>, what has not been rendered yet.</summary>
    public void RenderText(TextWriter output) => RenderText(output, RenderStyle.Current);

    /// <summary>
    /// The findings as text, each once: a second call says only what was reported
    /// since the first — the build renders after the front end and again after the gate, and the
    /// warnings were said twice. After <see cref="RenderStyle.MaxErrors"/> errors the rest is
    /// counted, not drawn, and one line says how much.
    /// </summary>
    public void RenderText(TextWriter output, RenderStyle style)
    {
        ArgumentNullException.ThrowIfNull(output);
        var (errors, others) = Draw(output, style);
        if (style.Said?.Keep(errors, others) != true) SayHidden(output, errors, others);
    }

    /// <summary>Runs <paramref name="renders"/>, which may render the findings of several
    /// compilations of one command: the limit is the command's, and so is the count of what is over
    /// it, said once after them.</summary>
    public static void WithOneCount(TextWriter output, Action renders)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(renders);
        var said = RenderStyle.Current.Said;
        said?.Hold();
        try
        {
            renders();
        }
        finally
        {
            if (said is not null)
            {
                var (errors, others) = said.Release();
                SayHidden(output, errors, others);
            }
        }
    }

    private static void SayHidden(TextWriter output, int errors, int others)
    {
        if (errors + others == 0) return;
        var what = errors == 1 ? "1 more error" : $"{errors} more errors";
        if (others > 0) what += others == 1 ? " and 1 more warning or hint" : $" and {others} more warnings or hints";
        output.Write($"note: {what} not shown; '--max-errors 0' shows all\n\n");
    }

    /// <summary>What has not been rendered yet, drawn up to the limit; what was over it, counted.</summary>
    private (int Errors, int Others) Draw(TextWriter output, RenderStyle style)
    {
        if (style.Events is { } events)
        {
            // the JSON form says every finding, each once; the limit is the drawing's
            foreach (var diagnostic in SortedSnapshot())
                if (_rendered.Add(diagnostic) && (style.Said?.First(KeyOf(diagnostic)) ?? true))
                    events.Diagnostic(_sourceManager, diagnostic, style);
            return (0, 0);
        }
        var renderer = new TextRenderer(_sourceManager, style);
        int hiddenErrors = 0, hiddenOthers = 0;
        foreach (var diagnostic in SortedSnapshot())
        {
            if (!_rendered.Add(diagnostic)) continue;
            // another compilation of the command said it already: a module two programs share
            if (style.Said is { } said && !said.First(KeyOf(diagnostic))) continue;
            if (style.MaxErrors > 0 && (style.Said?.ShownErrors ?? _shownErrors) >= style.MaxErrors)
            {
                if (diagnostic.Severity == Severity.Error) hiddenErrors++; else hiddenOthers++;
                continue;
            }
            renderer.Render(output, diagnostic);
            if (diagnostic.Severity == Severity.Error)
            {
                _shownErrors++;
                style.Said?.Shown();
            }
        }
        return (hiddenErrors, hiddenOthers);
    }

    public void RenderJson(TextWriter output)
    {
        if (output == null) throw new ArgumentNullException(nameof(output));
        
        output.Write("{\"diagnostics\":[");
        bool first = true;
        foreach (var diagnostic in SortedSnapshot())
        {
            if (first) first = false;
            else output.Write(",");

            string optionalPrimaryLabelPart = diagnostic.PrimaryLabel is { } primaryLabel
                ? $"\"primaryLabel\":\"{JsonEscapedStringHelper(primaryLabel)}\","
                : "";

            string optionalLabelsPart = "";
            if (diagnostic.Labels is { Count: > 0 } labels)
            {
                var labelParts = labels.Select(label =>
                    $"{{{JsonPositionPart(label.Span)}\"message\":\"{JsonEscapedStringHelper(label.Label)}\"}}");
                optionalLabelsPart = $"\"labels\":[{string.Join(",", labelParts)}],";
            }

            // A diagnostic without notes serializes without the notes key; each note carries its
            // kind and optional replacement fix.
            string optionalNotesPart = "";
            if (diagnostic.Notes is { Count: > 0 } notes)
            {
                var parts = notes.Select(note =>
                {
                    var kind = note.Kind switch
                    {
                        NoteKind.Help => "help",
                        NoteKind.Suggestion => "suggestion",
                        NoteKind.Category => "category",
                        _ => "note",
                    };
                    var fixPart = note.Fix is { } fix
                        ? $"\"fix\":{{{JsonPositionPart(fix.Span)}\"text\":\"{JsonEscapedStringHelper(fix.Text)}\",\"applicability\":\"{(fix.Applicability == Applicability.Safe ? "safe" : "needs-review")}\"}},"
                        : "";
                    return $"{{{JsonPositionPart(note.Location)}\"kind\":\"{kind}\",{fixPart}\"message\":\"{JsonEscapedStringHelper(note.Message)}\"}}";
                });
                optionalNotesPart = $"\"notes\":[{string.Join(",", parts)}],";
            }

            output.Write
            (
                $"{{\"code\":\"{JsonEscapedStringHelper(diagnostic.Code)}\",\"severity\":\"{diagnostic.Severity.ToDisplayString()}\","
                + JsonPositionPart(diagnostic.Span)
                + optionalPrimaryLabelPart
                + optionalLabelsPart
                + optionalNotesPart
                + $"\"message\":\"{JsonEscapedStringHelper(diagnostic.Message)}\"}}"
            );
        }
        output.Write("]}");
    }

    /// <summary>The <c>file</c>/<c>start</c>/<c>end</c> keys of a location, trailing comma
    /// included — empty for a span that has no file.</summary>
    private string JsonPositionPart(Span span)
    {
        if (!span.File.IsValid) return "";

        var startPos = _sourceManager.LocateStart(span);
        var endPos = _sourceManager.LocateEnd(span);
        return $"\"file\":\"{JsonEscapedStringHelper(_sourceManager.GetPath(span.File))}\","
               + $"\"start\":{{\"line\":{startPos.Line},\"column\":{startPos.Column},\"offset\":{span.Start}}},"
               + $"\"end\":{{\"line\":{endPos.Line},\"column\":{endPos.Column},\"offset\":{span.End}}},";
    }

    private string JsonEscapedStringHelper(string text)
    {
        StringBuilder sb = new();
        
        foreach (var c in text)
        {
            if (c == '"')
                sb.Append("\\\"");
            else if (c == '\\')
                sb.Append("\\\\");
            else if (c == '\n')
                sb.Append("\\n");
            else if (c == '\r')
                sb.Append("\\r");
            else if (c == '\t')
                sb.Append("\\t");
            else if (c == '\b')
                sb.Append("\\b");
            else if (c == '\f') 
                sb.Append("\\f");
            // DEL and C1 alongside C0: JSON permits them raw, and a consumer that prints this line
            // to a terminal would then be driven by it — 0x9B is CSI in the 8-bit encoding. Escaped
            // here rather than replaced as in the text renderer, because the JSON is read by a
            // program and has to carry the byte the file really held.
            else if (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F))
                sb.Append($"\\u{(int)c:x4}");
            else sb.Append(c);
        }
        return sb.ToString();
    }
}