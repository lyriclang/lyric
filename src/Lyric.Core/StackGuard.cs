using System.Runtime.CompilerServices;

namespace Lyric.Core;

/// <summary>
/// The compiler's recursions over types check here that there is stack left, and end in an
/// exception where there is not.
/// </summary>
/// <remarks>
/// <para>A stack overflow cannot be caught: the process ends with the runtime's "Stack overflow"
/// and a few thousand frames, exit 134, and no word about the program that was being compiled. A
/// recursion that asks first ends in <see cref="CompilerDepthException"/>, which the command line
/// reports like every failure of its own (<c>LYR-ICE0001</c>) with
/// <see cref="CompilerPosition"/>'s place.</para>
///
/// <para>The question is the runtime's (<see cref="RuntimeHelpers.TryEnsureSufficientExecutionStack"/>),
/// not a counter: it measures the stack that is left on this thread, so no number has to be
/// guessed per recursion, and a thread with a small stack is covered as well. Roslyn guards its
/// recursive visitors the same way.</para>
/// </remarks>
public static class StackGuard
{
    /// <summary>Whether this thread has stack left to go deeper, for a recursion that ends in a
    /// diagnostic of its own rather than in <see cref="CompilerDepthException"/>.</summary>
    public static bool HasRoom() => RuntimeHelpers.TryEnsureSufficientExecutionStack();

    /// <summary>Whether that room is still there <paramref name="kibibytes"/> further down: for a recursion whose
    /// step does more than the little <see cref="HasRoom()"/> promises.</summary>
    public static bool HasRoomFor(int kibibytes)
    {
        if (!HasRoom()) return false;
        if (kibibytes <= 0) return true;
        Span<byte> taken = stackalloc byte[1024];
        taken[0] = 0;
        return HasRoomFor(kibibytes - 1) && taken[0] == 0; // used after the call, so it is not a tail call
    }

    /// <summary>Throws when the stack is nearly spent; <paramref name="doing"/> names the
    /// recursion for the report ("lowering a type").</summary>
    public static void Check(string doing)
    {
        if (RuntimeHelpers.TryEnsureSufficientExecutionStack()) return;
        throw new CompilerDepthException(
            $"{doing} did not end before the compiler's stack was spent — a cycle in the compiler, or a program nested deeper than it can follow");
    }
}

/// <summary>A recursion of the compiler went as deep as its stack allows (<see cref="StackGuard"/>).</summary>
public sealed class CompilerDepthException(string message) : Exception(message);

/// <summary>
/// Where the compiler is at work — the function it checks or lowers — kept for one purpose: a
/// report of its own failure that names a place in the program.
/// </summary>
/// <remarks>
/// A crash has a stack trace of the compiler and, until this, nothing about the program: whoever
/// hit it had to bisect their source to find the declaration. The phases leave the place here as
/// they go; it costs two stores per function. Per thread, because a language server compiles on
/// several.
/// </remarks>
public static class CompilerPosition
{
    [ThreadStatic] private static SourceManager? _sources;
    [ThreadStatic] private static string? _phase;
    [ThreadStatic] private static string? _name;
    [ThreadStatic] private static Span _at;
    [ThreadStatic] private static CancellationToken _cancel;

    /// <summary>A compilation begins: the places that follow are in these sources.</summary>
    public static void Begin(SourceManager sources)
    {
        _sources = sources;
        _phase = null;
        _name = null;
    }

    /// <summary>The compiler turns to <paramref name="name"/> — <paramref name="phase"/> says what
    /// it does there ("checking", "lowering").</summary>
    public static void At(string phase, string name, Span at)
    {
        _cancel.ThrowIfCancellationRequested();
        _phase = phase;
        _name = name;
        _at = at;
    }

    /// <summary>Begins a compiler-position scope that clears the active place when disposed.</summary>
    public static IDisposable Scope(SourceManager sources, CancellationToken cancellation = default)
    {
        Begin(sources);
        _cancel = cancellation;
        return new ResetScope();
    }

    /// <summary>Stops the work of this thread where a token of its scope was cancelled: the places where the compiler goes on to the next
    /// function, site or module ask it.</summary>
    public static void Check() => _cancel.ThrowIfCancellationRequested();

    private sealed class ResetScope : IDisposable
    {
        public void Dispose() { End(); _cancel = default; }
    }

    /// <summary>The front end is done: what fails after it — the C compiler, the link — is at no
    /// declaration, and says none.</summary>
    public static void End()
    {
        _phase = null;
        _name = null;
        _at = default;
    }

    /// <summary><see cref="End"/>, and the sources are let go too: a build gives back what the
    /// front end held before it runs the C compiler.</summary>
    public static void Forget()
    {
        End();
        _sources = null;
    }

    /// <summary>"checking 'total' at src/main.lyr:5:1" — or <c>null</c> before the first
    /// declaration, or where the place cannot be read back.</summary>
    public static string? Describe()
    {
        if (_sources is null || _phase is null) return null;
        try
        {
            var position = _sources.LocateStart(_at);
            return $"{_phase} '{_name}' at {_sources.GetPath(_at.File)}:{position}";
        }
        catch (Exception)
        {
            // A report of a failure does not fail over its own decoration.
            return $"{_phase} '{_name}'";
        }
    }
}
