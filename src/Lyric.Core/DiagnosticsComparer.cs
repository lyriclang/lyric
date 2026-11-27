namespace Lyric.Core;

public class DiagnosticsComparer: IComparer<Diagnostic>
{
    public int Compare(Diagnostic x, Diagnostic y)
    {
        var fileIdComparison = x.Span.File.Value.CompareTo(y.Span.File.Value);
        if (fileIdComparison != 0) return fileIdComparison;
        var spanStartComparison = x.Span.Start.CompareTo(y.Span.Start);
        if (spanStartComparison != 0) return spanStartComparison;
        var spanEndComparison = x.Span.End.CompareTo(y.Span.End);
        if (spanEndComparison != 0) return spanEndComparison;
        var codeComparison = string.Compare(x.Code, y.Code, StringComparison.Ordinal);
        if (codeComparison != 0) return codeComparison;
        var severityComparison = x.Severity.CompareTo(y.Severity);
        if (severityComparison != 0) return severityComparison;
        return string.Compare(x.Message, y.Message, StringComparison.Ordinal);
    }
}