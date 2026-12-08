using Grpc.Core;

namespace BackupHub.Agent.Connection;

/// <summary>What the connection loop does after a stream ends.</summary>
public enum ConnectionOutcome
{
    /// <summary>Reconnect after the next backoff delay.</summary>
    Retry,

    /// <summary>Reconnect after the maximum delay: retrying soon cannot help.</summary>
    RetryAtMaximum,

    /// <summary>Stop the agent: the server no longer accepts its identity.</summary>
    Fatal,
}

/// <summary>
/// How the agent reacts to the end of a <c>Connect</c> stream (PROTOCOL.md, "Flux principal Connect"). Only
/// <c>UNAUTHENTICATED</c> (certificate unknown or revoked, agent no longer active) is fatal: reconnecting would be
/// refused forever. A replaced stream (<c>ABORTED</c>), network cuts and protocol errors reconnect.
/// </summary>
public static class ConnectionFailurePolicy
{
    public static ConnectionOutcome Classify(Exception? failure) => failure switch
    {
        RpcException { StatusCode: StatusCode.Unauthenticated } => ConnectionOutcome.Fatal,
        RpcException { StatusCode: StatusCode.FailedPrecondition } => ConnectionOutcome.RetryAtMaximum,
        _ => ConnectionOutcome.Retry,
    };
}
