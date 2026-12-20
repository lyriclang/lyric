using System.Runtime.InteropServices;

namespace Lyric5.Build;

/// <summary>
/// Which processes hold a file of a directory open. Windows refuses to delete a file a process
/// runs or has open, and the Restart Manager names that process; Linux and macOS delete such a
/// file without complaint, so there nothing is held and the answer is always empty.
/// </summary>
public static class FileHolders
{
    /// <summary>The processes holding a file under <paramref name="directory"/>, each as
    /// <c>name (pid)</c>; empty where none does, or where the system does not say.</summary>
    public static IReadOnlyList<string> Under(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory)) return [];
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToArray();
        if (files.Length == 0) return [];
        try
        {
            return Ask(files);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return OpenBlockers(files);
        }
    }

    /// <summary>The fallback where the Restart Manager does not answer: a program or library that
    /// cannot be opened exclusively is held, by a process it cannot name.</summary>
    private static IReadOnlyList<string> OpenBlockers(string[] files)
    {
        var held = new List<string>();
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            try { using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { held.Add($"a process (holding {Path.GetFileName(file)})"); }
            catch (UnauthorizedAccessException) { held.Add($"a process (holding {Path.GetFileName(file)})"); }
        }
        return held;
    }

    private static List<string> Ask(string[] files)
    {
        var key = new System.Text.StringBuilder(33);
        if (RmStartSession(out var session, 0, key) != 0) throw new InvalidOperationException("RmStartSession");
        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != 0) throw new InvalidOperationException("RmRegisterResources");
            uint needed = 0, count = 0;
            var result = RmGetList(session, out needed, ref count, null, out _);
            if (result == 0 && needed == 0) return [];
            const int MoreData = 234;
            for (var attempt = 0; result == MoreData && attempt < 5; attempt++)
            {
                var info = new RmProcessInfo[needed];
                count = needed;
                result = RmGetList(session, out needed, ref count, info, out _);
                if (result == 0)
                    return info.Take((int)count).Select(p => $"{p.AppName} (pid {p.Process.ProcessId})").Distinct().ToList();
            }
            if (result == 0) return [];
            throw new InvalidOperationException("RmGetList");
        }
        finally { RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME StartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TsSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[]? fileNames, uint apps, RmUniqueProcess[]? processes, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcessInfo[]? info, out uint reasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
