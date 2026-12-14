namespace BackupHub.Agent.Ipc;

/// <summary>
/// The local contract between the agent service and the tray client (docs/WINDOWS-CLIENT.md): one JSON object per line,
/// UTF-8, over a named pipe. The set of requests is closed and cannot stop, pause or reconfigure the agent: the client
/// can read the status, start a backup, stop the backup in progress and learn where the logs are, nothing else.
/// </summary>
public static class IpcProtocol
{
    /// <summary>The only version spoken; a request that names another one is refused.</summary>
    public const int Version = 1;

    /// <summary>A request is a few dozen bytes; a longer line is refused and the connection closed.</summary>
    public const int MaxRequestBytes = 16 * 1024;

    /// <summary>The status of 1 000 jobs (the most the agent holds) fits; a client refuses a longer line.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>The pipe name of a brand: its service name, so that two brands can live on one machine.</summary>
    public static string PipeName(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return serviceName + ".ipc";
    }
}

/// <summary>The closed set of requests. Adding one is a decision (SECURITY.md), pinned by a contract test.</summary>
public static class IpcRequestKinds
{
    public const string GetStatus = "GetStatus";
    public const string SubscribeEvents = "SubscribeEvents";
    public const string RunJobNow = "RunJobNow";
    public const string CancelRun = "CancelRun";
    public const string GetLogPath = "GetLogPath";

    public static IReadOnlyList<string> All { get; } = [GetStatus, SubscribeEvents, RunJobNow, CancelRun, GetLogPath];
}

/// <summary>The stable error codes of a refused request. No message ever carries a secret or a file name.</summary>
public static class IpcErrors
{
    public const string UnsupportedVersion = "UNSUPPORTED_VERSION";
    public const string UnknownRequest = "UNKNOWN_REQUEST";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string Busy = "BUSY";
    public const string NotRunning = "NOT_RUNNING";
    public const string NotAvailable = "NOT_AVAILABLE";
    public const string TooManySubscribers = "TOO_MANY_SUBSCRIBERS";
}
