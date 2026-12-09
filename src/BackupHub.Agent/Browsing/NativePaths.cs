using System.Runtime.InteropServices;
using BackupHub.Contracts.V1;
using Microsoft.Win32.SafeHandles;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// What the operating system says of a path, without reading any content: the final path once every link, junction,
/// short (8.3) name and case difference is resolved, and whether the agent may read it. .NET has no portable API for
/// either, hence <c>realpath</c>/<c>access</c> on Unix and <c>GetFinalPathNameByHandle</c>/<c>CreateFile</c> with no
/// data read on Windows.
/// </summary>
public static partial class NativePaths
{
    /// <summary>The real path of an existing file or directory, as the kernel resolves it.</summary>
    /// <exception cref="BrowsingException">Not found, refused, a link loop, or a target on the network.</exception>
    public static string Resolve(string path) => OperatingSystem.IsWindows() ? ResolveWindows(path) : ResolveUnix(path);

    /// <summary>Whether the agent may read the file or list the directory. Opens nothing on Unix, reads nothing on Windows.</summary>
    public static bool CanRead(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = CreateFile(path, FileReadData, ShareAll, 0, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, 0);
            return !handle.IsInvalid;
        }

        return Access(path, isDirectory ? ReadOk | ExecuteOk : ReadOk) == 0;
    }

    private static string ResolveUnix(string path)
    {
        var resolved = RealPath(path, 0);
        if (resolved == 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw errno switch
            {
                ENoEnt or ENotDir => new BrowsingException(ResponseStatus.ErrorNotFound, "Directory not found."),
                EAcces => new BrowsingException(ResponseStatus.ErrorForbiddenPath, "Access denied by the system."),
                _ when errno == ELoop => new BrowsingException(ResponseStatus.ErrorForbiddenPath, "Too many levels of symbolic links."),
                _ => new BrowsingException(ResponseStatus.ErrorInternal, $"The path cannot be resolved (errno {errno})."),
            };
        }

        try
        {
            return Marshal.PtrToStringUTF8(resolved)!;
        }
        finally
        {
            Free(resolved);
        }
    }

    private static unsafe string ResolveWindows(string path)
    {
        // No access right: the handle only names the object. Without FILE_FLAG_OPEN_REPARSE_POINT links are followed.
        using var handle = CreateFile(path, 0, ShareAll, 0, OpenExisting, FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            throw error switch
            {
                ErrorFileNotFound or ErrorPathNotFound => new BrowsingException(ResponseStatus.ErrorNotFound, "Directory not found."),
                ErrorAccessDenied => new BrowsingException(ResponseStatus.ErrorForbiddenPath, "Access denied by the system."),
                ErrorCantResolveFilename => new BrowsingException(ResponseStatus.ErrorForbiddenPath, "Too many levels of symbolic links."),
                ErrorInvalidName => new BrowsingException(ResponseStatus.ErrorInvalid, "Invalid path."),
                _ => new BrowsingException(ResponseStatus.ErrorInternal, $"The path cannot be resolved (error {error})."),
            };
        }

        var buffer = new char[1024];
        while (true)
        {
            uint length;
            fixed (char* chars = buffer)
            {
                length = GetFinalPathNameByHandle(handle, chars, (uint)buffer.Length, 0);
            }

            if (length == 0)
            {
                throw new BrowsingException(ResponseStatus.ErrorInternal, $"The path cannot be resolved (error {Marshal.GetLastPInvokeError()}).");
            }

            if (length < buffer.Length)
            {
                return FromFinalPath(new string(buffer, 0, (int)length));
            }

            buffer = new char[length];
        }
    }

    /// <summary><c>\\?\C:\dir</c> becomes <c>C:\dir</c>; a network or device target is never browsable.</summary>
    public static string FromFinalPath(string finalPath)
    {
        const string Prefix = @"\\?\";
        if (!finalPath.StartsWith(Prefix, StringComparison.Ordinal)
            || finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || finalPath.Length < Prefix.Length + 3
            || finalPath[Prefix.Length + 1] != ':')
        {
            throw new BrowsingException(ResponseStatus.ErrorForbiddenPath, "The path leads outside the local drives.");
        }

        return finalPath[Prefix.Length..];
    }

    private const int ENoEnt = 2;
    private const int EAcces = 13;
    private const int ENotDir = 20;
    private static readonly int ELoop = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 62 : 40;
    private const int ReadOk = 4;
    private const int ExecuteOk = 1;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidName = 123;
    private const int ErrorCantResolveFilename = 1921;
    private const uint FileReadData = 0x1;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;
    private const uint FlagOpenReparsePoint = 0x00200000;

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint RealPath(string path, nint resolved);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(nint pointer);

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Access(string path, int mode);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* filePath, uint filePathLength, uint flags);
}
