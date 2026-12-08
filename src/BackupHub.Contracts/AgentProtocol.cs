namespace BackupHub.Contracts;

/// <summary>Version of the agents channel protocol, sent in <c>Hello</c> and <c>Welcome</c> (PROTOCOL.md).</summary>
public static class AgentProtocol
{
    /// <summary>Major version spoken by this build. A change that breaks older agents increments it.</summary>
    public const uint Version = 1;

    /// <summary>True when a peer announcing <paramref name="version"/> can talk to this build.</summary>
    public static bool IsCompatible(uint version) => version == Version;
}
