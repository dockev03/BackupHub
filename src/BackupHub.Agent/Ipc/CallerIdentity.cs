using System.IO.Pipes;

namespace BackupHub.Agent.Ipc;

/// <summary>What the agent knows about the local user behind a pipe connection.</summary>
public enum CallerLevel
{
    /// <summary>Any authenticated local user.</summary>
    User,

    /// <summary>A member of the local Administrators group, or the system itself.</summary>
    Administrator,
}

/// <param name="Level">Decided by the operating system's token of the caller, never by anything the caller says.</param>
/// <param name="Name">The account name, for the agent's own log only.</param>
public sealed record CallerIdentity(CallerLevel Level, string Name);

/// <summary>Tells who is on the other end of a pipe connection; null when it cannot be told (the connection is then closed).</summary>
public interface ICallerIdentityResolver
{
    CallerIdentity? Resolve(NamedPipeServerStream pipe);
}

/// <summary>Creates the pipe instances the server listens on, with the access rules of the platform.</summary>
public interface IPipeServerFactory
{
    /// <summary>An unconnected instance, opened for asynchronous use.</summary>
    NamedPipeServerStream Create();
}
