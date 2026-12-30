using Lyric.Core;

namespace Lyric.Sema;

/// <summary>
/// The "did you mean" candidate for a name that resolved to nothing.
///
/// <para>One suggestion or none: a wrong guess is worse than no guess, so a tie between two
/// equally close names answers nothing, and the edit budget shrinks with the name — a four-letter
/// word one typo away is plausible, two typos away it is a different word.</para>
///
/// <para>Where no name is a typo away, one made of the same words answers: a word more or less
/// between the first and the last (<c>removeDirAll</c>, <c>removeAll</c>), or a word cut short
/// (<c>ofMicroseconds</c>, <c>ofMicros</c>).</para>
/// </summary>
internal static class NameSuggestion
{
    /// <summary>The suggestion as a ready note, or <c>null</c> for none.</summary>
    public static DiagnosticNote? Note(string written, IEnumerable<string> candidates) =>
        For(written, candidates) is { } best ? DiagnosticNote.Help($"did you mean '{best}'?") : null;

    /// <summary>The suggestion as a change of the name at <paramref name="at"/> — one a reader
    /// decides on: a close name is a guess.</summary>
    public static DiagnosticNote? Note(string written, IEnumerable<string> candidates, Span at) =>
        For(written, candidates) is { } best
            ? DiagnosticNote.Suggest($"did you mean '{best}'?", new Replacement(at, best, Applicability.NeedsReview))
            : null;

    public static string? For(string written, IEnumerable<string> candidates)
    {
        // 'p.' with nothing after the dot yet, which an editor asks about at every keystroke
        if (written.Length == 0) return null;
        var names = candidates as IReadOnlyCollection<string> ?? candidates.ToList();
        var (typo, tie) = Typo(written, names);
        return tie ? null : typo ?? SameWords(written, names);
    }

    private static (string? Best, bool Tie) Typo(string written, IEnumerable<string> candidates)
    {
        var budget = written.Length <= 4 ? 1 : 2;
        string? best = null;
        var bestDistance = budget + 1;
        var tie = false;

        foreach (var candidate in candidates)
        {
            if (candidate == written || candidate == "_") continue;
            if (Math.Abs(candidate.Length - written.Length) > budget) continue;
            // of three letters one is a third of the name, and the first one says most: 'nan' is no 'tan'
            if (written.Length <= 3 && candidate.Length > 0
                && char.ToLowerInvariant(candidate[0]) != char.ToLowerInvariant(written[0])) continue;

            var distance = Bounded(written, candidate, budget);
            if (distance > budget) continue;

            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
                tie = false;
            }
            // The same name reachable through two scopes is one candidate, not a tie.
            else if (distance == bestDistance && candidate != best)
            {
                tie = true;
            }
        }

        return (best, tie);
    }

    private static string? SameWords(string written, IEnumerable<string> candidates)
    {
        var words = Words(written);
        if (words.Count < 2) return null;
        string? best = null;
        foreach (var candidate in candidates)
        {
            if (candidate == written) continue;
            var other = Words(candidate);
            var same = other.Count == words.Count
                ? other.Zip(words).All(pair => Stands(pair.First, pair.Second))
                // a word in the middle: the first says what is done, the last to what
                : Math.Abs(other.Count - words.Count) == 1 && Math.Min(other.Count, words.Count) >= 2
                    && other[0] == words[0] && other[^1] == words[^1]
                    && (other.Count < words.Count ? Within(other, words) : Within(words, other));
            if (!same) continue;
            if (best is not null && best != candidate) return null;
            best = candidate;
        }
        return best;
    }

    /// <summary>The words of a name, lowercased: split before a capital and at '_'.</summary>
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var from = 0;
        for (var i = 1; i <= name.Length; i++)
        {
            if (i < name.Length && name[i] != '_' && !(char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))) continue;
            var word = name[from..i].Trim('_').ToLowerInvariant();
            if (word.Length > 0) words.Add(word);
            from = i;
        }
        return words;
    }

    /// <summary>Whether two words say the same: equal, one the other cut short ('secs',
    /// 'seconds'), or 'from' and 'of', which a constructor is called by.</summary>
    private static bool Stands(string a, string b)
    {
        if (a == b || a is "from" && b is "of" || a is "of" && b is "from") return true;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        var stem = shorter.TrimEnd('s');
        return stem.Length >= 3 && longer.StartsWith(stem, StringComparison.Ordinal);
    }

    /// <summary>Whether the words of the shorter name stand in the longer one, in their order.</summary>
    private static bool Within(List<string> shorter, List<string> longer)
    {
        var at = 0;
        foreach (var word in longer)
            if (at < shorter.Count && word == shorter[at]) at++;
        return at == shorter.Count;
    }

    /// <summary>Levenshtein distance, capped: anything beyond <paramref name="budget"/> comes
    /// back as <c>budget + 1</c> — the caller only asks "close enough or not".</summary>
    private static int Bounded(string a, string b, int budget)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowMinimum = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substitution = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), substitution);
                rowMinimum = Math.Min(rowMinimum, current[j]);
            }
            if (rowMinimum > budget) return budget + 1;
            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
