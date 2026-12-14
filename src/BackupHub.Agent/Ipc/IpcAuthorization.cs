using BackupHub.Agent.Configuration;

namespace BackupHub.Agent.Ipc;

/// <summary>Who may call what (docs/WINDOWS-CLIENT.md). The table is the whole policy: no request is allowed by default.</summary>
public static class IpcAuthorization
{
    /// <param name="request">One of <see cref="BackupHub.Agent.Ipc.IpcRequestKinds"/>; any other value is refused.</param>
    public static bool IsAllowed(string request, CallerLevel caller, TrayRunPolicy runNow) => request switch
    {
        IpcRequestKinds.GetStatus or IpcRequestKinds.SubscribeEvents => true,
        IpcRequestKinds.RunJobNow or IpcRequestKinds.CancelRun => runNow switch
        {
            TrayRunPolicy.Everyone => true,
            TrayRunPolicy.Admins => caller == CallerLevel.Administrator,
            _ => false,
        },
        IpcRequestKinds.GetLogPath => caller == CallerLevel.Administrator,
        _ => false,
    };
}
