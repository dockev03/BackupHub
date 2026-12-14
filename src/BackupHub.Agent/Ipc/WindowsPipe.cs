using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BackupHub.Agent.Ipc;

/// <summary>
/// The pipe of the Windows service. Access rules: SYSTEM and the Administrators have full control, the authenticated
/// users read and write, and every network logon is refused (a pipe is otherwise reachable over SMB). Nobody but the
/// service may create an instance: the first one is created exclusively, so another process cannot take the name.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPipeServerFactory(string pipeName) : IPipeServerFactory
{
    private int _created;

    public NamedPipeServerStream Create()
    {
        var options = PipeOptions.Asynchronous;
        if (Interlocked.Exchange(ref _created, 1) == 0)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, LocalIpcServer.MaxConnections, PipeTransmissionMode.Byte, options, 0, 0, BuildSecurity());
    }

    public static PipeSecurity BuildSecurity()
    {
        var security = new PipeSecurity();
        // A network logon is refused first, whatever its group: deny rules win over allow rules at equal order.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.ReadWrite, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }
}

/// <summary>
/// Reads the caller's token while impersonating it (<c>RunAsClient</c>). Administrator means a member of the local
/// Administrators group: the tray runs without elevation, and an administrator's filtered token still lists the group
/// (as "deny only"), which is what is read here.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCallerIdentityResolver : ICallerIdentityResolver
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public CallerIdentity? Resolve(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        CallerIdentity? caller = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            var administrator = identity.IsSystem || (identity.Groups?.Contains(Administrators) ?? false);
            caller = new CallerIdentity(administrator ? CallerLevel.Administrator : CallerLevel.User, identity.Name);
        });
        return caller;
    }
}
