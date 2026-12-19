using System.Globalization;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Connection;

/// <summary>The server broke the protocol of the agents channel; the agent reconnects.</summary>
public sealed class AgentProtocolException(string message) : Exception(message);

/// <summary>What the server asks of the agent in <c>Welcome</c>.</summary>
/// <param name="RenewalWindow">Renew the certificate once less than this remains; null when the server does not say.</param>
/// <param name="ConsoleUrl">Address of the web console; null when the server gives none or one the tray may not open.</param>
/// <param name="ConsoleUrlIgnored">The server gave an address the tray may not open (dropped, never logged).</param>
public sealed record WelcomeTerms(TimeSpan HeartbeatInterval, TimeSpan? RenewalWindow, Uri? ConsoleUrl = null, bool ConsoleUrlIgnored = false);

/// <summary>Checks the answer to <c>Hello</c> before the agent relies on it.</summary>
public static class WelcomeValidator
{
    /// <summary>Bounds of the heartbeat interval, those of the server option.</summary>
    public static readonly TimeSpan MinHeartbeatInterval = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromMinutes(10);

    /// <summary>Bounds of the renewal window (the server option allows 1 min to 364 days).</summary>
    public static readonly TimeSpan MinRenewalWindow = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan MaxRenewalWindow = TimeSpan.FromDays(365);

    /// <exception cref="AgentProtocolException">Not a <c>Welcome</c>, another agent, another protocol, an interval or a window out of bounds.</exception>
    public static WelcomeTerms Validate(ServerMessage message, Guid agentId)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.PayloadCase != ServerMessage.PayloadOneofCase.Welcome)
        {
            throw new AgentProtocolException($"The server answered Hello with {message.PayloadCase} instead of Welcome.");
        }

        var welcome = message.Welcome;
        if (!Guid.TryParse(welcome.AgentId, out var welcomed) || welcomed != agentId)
        {
            throw new AgentProtocolException("The server welcomed another agent than the one named by the certificate.");
        }

        if (!AgentProtocol.IsCompatible(welcome.ProtocolVersion))
        {
            throw new AgentProtocolException(string.Create(
                CultureInfo.InvariantCulture, $"The server speaks protocol {welcome.ProtocolVersion}, this agent {AgentProtocol.Version}."));
        }

        var interval = TimeSpan.FromSeconds(welcome.HeartbeatIntervalSeconds);
        if (interval < MinHeartbeatInterval || interval > MaxHeartbeatInterval)
        {
            throw new AgentProtocolException(string.Create(
                CultureInfo.InvariantCulture, $"Heartbeat interval {welcome.HeartbeatIntervalSeconds} s out of bounds."));
        }

        TimeSpan? window = null;
        if (welcome.CertificateRenewalWindowSeconds != 0)
        {
            if (welcome.CertificateRenewalWindowSeconds < MinRenewalWindow.TotalSeconds || welcome.CertificateRenewalWindowSeconds > MaxRenewalWindow.TotalSeconds)
            {
                throw new AgentProtocolException(string.Create(
                    CultureInfo.InvariantCulture, $"Certificate renewal window {welcome.CertificateRenewalWindowSeconds} s out of bounds."));
            }

            window = TimeSpan.FromSeconds(welcome.CertificateRenewalWindowSeconds);
        }

        // Only shown to the tray: an address it may not open is dropped, it does not break the connection.
        var ignored = !ConsoleAddress.TryParse(welcome.ConsoleUrl, out var consoleUrl) && welcome.ConsoleUrl.Length != 0;
        return new WelcomeTerms(interval, window, consoleUrl, ignored);
    }
}
