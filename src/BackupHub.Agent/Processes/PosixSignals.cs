using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BackupHub.Agent.Processes;

/// <summary>Sends <c>SIGINT</c> to a child process (Linux and macOS): what Ctrl+C does in a terminal.</summary>
internal static partial class PosixSignals
{
    /// <summary>The same number on Linux and macOS.</summary>
    private const int SigInt = 2;

    /// <returns>False when the signal could not be sent (process gone, Windows): the caller kills it instead.</returns>
    public static bool Interrupt(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return !process.HasExited && Kill(process.Id, SigInt) == 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Kill(int pid, int signal);
}
