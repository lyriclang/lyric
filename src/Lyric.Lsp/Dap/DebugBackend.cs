namespace Lyric.Lsp.Dap;

/// <summary>
/// The debugger the adapter runs behind itself: where its DAP program is, and what is said where it is
/// not there. <c>lyric dap</c> speaks the editor's DAP and passes it on to the program the backend names; a
/// program of Lyric's own, written one day, is another backend — the one place the adapter chooses
/// between them. Only lldb-dap is one today; the launch commands and the rewriting of what it answers
/// are still lldb's, in <see cref="DapAdapter"/>.
/// </summary>
public interface IDebugBackend
{
    /// <summary>The DAP program to start, or <c>null</c> where there is none.</summary>
    string? Locate();

    /// <summary>What is said where <see cref="Locate"/> found none.</summary>
    string NotFound { get; }

    /// <summary>The <c>id</c> of the error the editor gets with it: a client that knows it can offer the install.</summary>
    int NotFoundId { get; }
}

/// <summary>
/// lldb-dap. In this order: the program <c>LYRIC_LLDB_DAP</c> names, the lldb the toolchain manages
/// (<c>lyric toolchain install lldb</c>, on Windows, where LLVM's own lldb needs a Python it does not
/// bring), the one on the PATH or the system's own (<c>lldb-dap</c>, <c>lldb-dap-N</c>, Xcode's).
/// </summary>
/// <param name="managed">The lldb-dap of the managed lldb, where it is installed; <c>null</c> elsewhere.</param>
/// <param name="configured">The value of <c>LYRIC_LLDB_DAP</c>; the environment's where not given.</param>
public sealed class LldbBackend(string? managed, string? configured = null) : IDebugBackend
{
    /// <summary>The error id the editor's client recognises: no lldb is installed.</summary>
    public const int NoLldb = 4101;

    public string? Locate()
    {
        if ((configured ?? Environment.GetEnvironmentVariable("LYRIC_LLDB_DAP")) is { Length: > 0 } named) return named;
        if (managed is not null && File.Exists(managed)) return managed;
        return DapAdapter.FindLldbDap();
    }

    public int NotFoundId => NoLldb;

    public string NotFound => OperatingSystem.IsWindows()
        ? "no lldb is installed: 'lyric toolchain install lldb' installs the one this toolchain debugs with (182 MB, once for every Lyric version), or LYRIC_LLDB_DAP names an lldb-dap"
        : "lldb-dap was not found: install LLVM's lldb, or set LYRIC_LLDB_DAP to it";
}
