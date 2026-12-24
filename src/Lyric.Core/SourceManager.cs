using System.Text;

namespace Lyric.Core;

public sealed class SourceManager
{
    private record class FileEntry
    {
        public required string Path { get; init; }
        public required string Text { get; init; }
        public required int[] LineStarts { get; init; }
        public Synthesized? Origin { get; init; }
    }

    /// <summary>Where a synthesized file comes from: the written node it stands for (a conformance
    /// list entry, a declaration, a macro's site) and how to name it in a diagnostic (<c>"'Equatable'
    /// synthesized for 'P'"</c>), with notes every error in the file carries (the quote an expansion
    /// came from). Nobody wrote the file, so nothing in it can be pointed at.</summary>
    public readonly record struct Synthesized(Span At, string Label, IReadOnlyList<DiagnosticNote>? Notes = null);

    /// <summary>A file the compiler wrote on the program's behalf (a conformance's synthesis, a
    /// macro's expansion). It parses and checks like any other; its diagnostics are
    /// re-pointed at <paramref name="at"/> by the <see cref="DiagnosticEngine"/>.</summary>
    public FileId AddSynthesized(string displayName, string text, Span at, string label, IReadOnlyList<DiagnosticNote>? notes = null)
    {
        var id = AddVirtual(displayName, text);
        _files[id.Value - 1] = _files[id.Value - 1] with { Origin = new Synthesized(at, label, notes) };
        Index(id, at.File);
        _byName[displayName] = id;
        return id;
    }

    /// <summary>What <see cref="AddSynthesized"/> does, but a file of the same name that was let go (<see cref="Retire"/>) is written again
    /// instead of a new one added: a file written for a place that is declared again over and over does not make the manager grow.</summary>
    public FileId ReuseSynthesized(string displayName, string text, Span at, string label, IReadOnlyList<DiagnosticNote>? notes = null)
    {
        if (!_byName.TryGetValue(displayName, out var id) || _files[id.Value - 1].Origin is not null)
            return AddSynthesized(displayName, text, at, label, notes);
        Update(id, text);
        _files[id.Value - 1] = _files[id.Value - 1] with { Origin = new Synthesized(at, label, notes) };
        Index(id, at.File);
        return id;
    }

    private readonly Dictionary<string, FileId> _byName = new();
    private readonly Dictionary<FileId, List<FileId>> _writtenFor = new();

    private void Index(FileId written, FileId forFile)
    {
        if (!_writtenFor.TryGetValue(forFile, out var list)) _writtenFor[forFile] = list = new();
        if (!list.Contains(written)) list.Add(written);
    }

    /// <summary>The synthesized files that were written for places of <paramref name="file"/>, those let go not among them.</summary>
    public IReadOnlyList<FileId> WrittenFor(FileId file) =>
        _writtenFor.TryGetValue(file, out var list) ? list.Where(f => _files[f.Value - 1].Origin is { } o && o.At.File == file).ToList() : [];

    /// <summary>The offset of a line and column (1-based, as the diagnostics count), or -1 for a
    /// line the file does not have; a column past the line's end is clamped to the text.</summary>
    public int OffsetAt(FileId id, int line, int column)
    {
        if (!id.IsValid || id.Value > _files.Count) return -1;
        var entry = _files[id.Value - 1];
        if (line < 1 || line > entry.LineStarts.Length) return -1;
        var offset = entry.LineStarts[line - 1] + Math.Max(column - 1, 0);
        return offset <= entry.Text.Length ? offset : -1;
    }

    /// <summary>The origin of a synthesized file; <c>null</c> for one that was written.</summary>
    public Synthesized? OriginOf(FileId id) =>
        id.IsValid && id.Value <= _files.Count ? _files[id.Value - 1].Origin : null;
    
    private readonly List<FileEntry> _files = new();

    /// <summary>A manager that holds this one's files under the same ids, and adds its own after
    /// them: a parse shared by compilations that follow each other (the standard library's, in an
    /// editor). The entries are immutable; the two lists are not shared.</summary>
    public SourceManager Fork()
    {
        var fork = new SourceManager();
        fork._files.AddRange(_files);
        foreach (var (name, id) in _byName) fork._byName[name] = id;
        foreach (var (file, list) in _writtenFor) fork._writtenFor[file] = [.. list];
        return fork;
    }

    public int FileCount => _files.Count;
    
    public int LineCount(FileId id)
    {
        if (!id.IsValid) throw new ArgumentException($"invalid file id:{id.Value}", nameof(id));
        if (id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        return _files[id.Value - 1].LineStarts.Length;
    }
    
    public FileId AddFromDisk(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        return AddVirtual(path, text);
    }

    public FileId AddVirtual(string displayName, string text)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(text);
        
        List<int> lineStarts = new();
        lineStarts.Add(0);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') lineStarts.Add(i + 1);
        }
        _files.Add(new FileEntry { Path = displayName, Text = text, LineStarts = lineStarts.ToArray() });
        return new FileId(_files.Count);
    }

    /// <summary>Gives a file new text under the same id: what a module is read from again when it is edited. Spans of the old text mean
    /// nothing in it any more.</summary>
    public void Update(FileId id, string text)
    {
        if (!id.IsValid || id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') starts.Add(i + 1);
        var old = _files[id.Value - 1];
        _files[id.Value - 1] = new FileEntry { Path = old.Path, Text = text, LineStarts = starts.ToArray(), Origin = old.Origin };
    }

    /// <summary>Takes the origin off a file that was written for a place of another: it was written for text that is no longer there.</summary>
    public void Retire(FileId id)
    {
        if (!id.IsValid || id.Value > _files.Count) return;
        _files[id.Value - 1] = _files[id.Value - 1] with { Origin = null };
    }

    /// <summary>Says where a synthesized file was written for, when that place moved.</summary>
    public void MoveOrigin(FileId id, Span at)
    {
        var entry = _files[id.Value - 1];
        if (entry.Origin is { } origin)
        {
            _files[id.Value - 1] = entry with { Origin = origin with { At = at } };
            Index(id, at.File);
        }
    }

    public string GetText(FileId id)
    {
        if (!id.IsValid) throw new ArgumentException($"invalid file id:{id.Value}", nameof(id));
        if (id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        return _files[id.Value - 1].Text;
    }

    public string GetPath(FileId id)
    {
        if (!id.IsValid) throw new ArgumentException("invalid file id", nameof(id));
        if (id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        return _files[id.Value - 1].Path;
    }

    public LinePosition Locate(FileId id, int offset)
    {
        if (!id.IsValid) throw new ArgumentException("invalid file id", nameof(id));
        if (id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        var fileEntry = _files[id.Value - 1];
        if (offset < 0 || offset > fileEntry.Text.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        var lineStarts = fileEntry.LineStarts;
        var index = Array.BinarySearch(lineStarts, offset);
        var lineIndex = index >= 0 ? index : Math.Clamp(~index - 1, 0, lineStarts.Length - 1);
        return new LinePosition(lineIndex + 1, offset - lineStarts[lineIndex] + 1);
    }

    public LinePosition LocateStart(Span span)
    {
        return Locate(span.File, span.Start);
    }
    
    public LinePosition LocateEnd(Span span)
    {
        return Locate(span.File, span.End);
    }

    public string GetLineText(FileId id, int line)
    {
        if (!id.IsValid) throw new ArgumentException("invalid file id", nameof(id));
        if (id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        var fileEntry = _files[id.Value - 1];
        if (line < 1 || line > fileEntry.LineStarts.Length) throw new ArgumentOutOfRangeException(nameof(line));
        
        var start = fileEntry.LineStarts[line - 1];
        var end = (line == LineCount(id)) ? fileEntry.Text.Length : fileEntry.LineStarts[line];
        
        if (end > start && fileEntry.Text[end-1] == '\n') end--;
        if (end > start && fileEntry.Text[end - 1] == '\r') end--;
        var length = end - start;
        return fileEntry.Text.Substring(start, length);
    }

    public ReadOnlySpan<char> Slice(Span span)
    {
        var id = span.File;
        if (!id.IsValid) throw new ArgumentException("invalid file id", nameof(id));
        if (id.Value > _files.Count) throw new ArgumentException($"no file with id:{id.Value}", nameof(id));
        
        if (span.Start < 0 || span.Start > _files[id.Value - 1].Text.Length) throw new ArgumentOutOfRangeException(nameof(span.Start));
        if (span.End < 0 || span.End > _files[id.Value - 1].Text.Length) throw new ArgumentOutOfRangeException(nameof(span.End));
        return _files[id.Value - 1].Text.AsSpan(span.Start, span.End - span.Start);
    }
}