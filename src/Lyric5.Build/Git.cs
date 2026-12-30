using Lyric5.Toolchain;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Lyric5.Build;

/// <summary>
/// The git command line, as the toolchain reads packages from git with it
/// The user's own git — its configuration and its credentials — that never asks on the
/// terminal (<c>GIT_TERMINAL_PROMPT=0</c>): a build waiting for a password nobody is asked for
/// hangs.
/// </summary>
internal static class Git
{
    /// <summary>The exit code of a git that was killed on its timeout.</summary>
    public const int TimedOut = -1;

    /// <param name="Exit">git's exit code.</param>
    /// <param name="Output">Its standard output as bytes: an archive is no text.</param>
    /// <param name="Error">Its standard error.</param>
    public sealed record Result(int Exit, byte[] Output, string Error)
    {
        public string Text => Encoding.UTF8.GetString(Output).Trim();
    }

    /// <summary>Runs git with <paramref name="arguments"/> to its end, or kills it after
    /// <paramref name="timeout"/> (exit -1).</summary>
    /// <exception cref="GitMissingException">There is no git to run.</exception>
    public static Result Run(IEnumerable<string> arguments, TimeSpan timeout)
    {
        var info = new ProcessStartInfo("git")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        Process? started;
        try { started = Process.Start(info); }
        catch (Win32Exception e) when (e.NativeErrorCode == 2) { throw new GitMissingException(); }
        catch (Win32Exception e) { throw new ProcessStartException("git", e); }
        using var process = started ?? throw new GitMissingException();
        // A child that inherits the caller's standard input waits on it: inside a language server that
        // is the transport pipe, and git stalls until the client writes a byte.
        process.StandardInput.Close();
        using var output = new MemoryStream();
        // both streams on threads of their own, not with asynchronous reads: those wait for a thread
        // of the pool, and on a busy pool git waited in its write to a full pipe (see ProcessRunner)
        var error = "";
        var copying = Read(() => process.StandardOutput.BaseStream.CopyTo(output));
        var reading = Read(() => error = process.StandardError.ReadToEnd());
        if (!process.WaitForExit(timeout))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new Result(TimedOut, [], $"git did not finish within {timeout.TotalMinutes:0} minutes");
        }
        copying.Join();
        reading.Join();
        return new Result(process.ExitCode, output.ToArray(), error.Trim());
    }

    private static Thread Read(Action read)
    {
        var thread = new Thread(() =>
        {
            // a killed git's streams are closed under the thread
            try { read(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }) { IsBackground = true };
        thread.Start();
        return thread;
    }
}

/// <summary>No git on the PATH.</summary>
internal sealed class GitMissingException() : Exception("git was not found on the PATH");
