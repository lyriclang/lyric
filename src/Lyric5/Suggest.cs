namespace Lyric5;

/// <summary>The word a mistyped one most likely meant: <c>lyric bild</c> → <c>build</c>,
/// <c>--relase</c> → <c>--release</c>.</summary>
internal static class Suggest
{
    /// <summary>The nearest of <paramref name="candidates"/> to <paramref name="typed"/> — one edit
    /// (a letter added, dropped, changed, or two swapped) per three letters, at most two —, or
    /// <c>null</c> where none is near. The first of equally near ones wins.</summary>
    public static string? Closest(string typed, IEnumerable<string> candidates)
    {
        var allowed = Math.Min(2, Math.Max(1, typed.TrimStart('-').Length / 3));
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var candidate in candidates.Distinct())
        {
            var distance = Distance(typed, candidate);
            if (distance < bestDistance && distance <= allowed && distance < candidate.TrimStart('-').Length)
            {
                best = candidate;
                bestDistance = distance;
            }
        }
        return best;
    }

    /// <summary>The ending of a refusal naming the nearest candidate: <c>; did you mean 'build'?</c>,
    /// or nothing.</summary>
    public static string DidYouMean(string typed, IEnumerable<string> candidates) =>
        Closest(typed, candidates) is { } near ? $"; did you mean '{near}'?" : "";

    /// <summary>The edits between two words, a swap of neighbours counting as one.</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }
}
