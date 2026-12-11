using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Agents;

/// <summary>Section <c>BackupHub:Agents</c>: the agents channel (gRPC, mTLS) and the enrollment.</summary>
public sealed class AgentsOptions
{
    public const string SectionName = "BackupHub:Agents";

    /// <summary>Dedicated port of the agents channel, TLS terminated by the server itself (ADR-0002).</summary>
    [Range(1, 65535)]
    public int Port { get; set; } = 9443;

    /// <summary>
    /// IP addresses and DNS names the agents use to reach the server, comma-separated, written in the channel
    /// certificate. Empty: the host of the public URL, plus localhost.
    /// </summary>
    public string SubjectAltNames { get; set; } = string.Empty;

    /// <summary>Validity of the agent certificates (SECURITY.md S3: 90 days by default).</summary>
    [Range(typeof(TimeSpan), "00:05:00", "365.00:00:00")]
    public TimeSpan CertificateLifetime { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// An agent renews its certificate once less than this remains (SECURITY.md S3: 30 days by default). Sent to the
    /// agents in <c>Welcome</c>; shorter than <see cref="CertificateLifetime"/>.
    /// </summary>
    [Range(typeof(TimeSpan), "00:01:00", "364.00:00:00")]
    public TimeSpan CertificateRenewalWindow { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Validity of an enrollment token (SECURITY.md S3: 60 minutes by default).</summary>
    [Range(typeof(TimeSpan), "00:01:00", "7.00:00:00")]
    public TimeSpan EnrollmentTokenLifetime { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>Enroll calls accepted per client address and window.</summary>
    [Range(1, 1_000_000)]
    public int EnrollRateLimitPermitLimit { get; set; } = 10;

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan EnrollRateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Heartbeat interval asked of the agents in <c>Welcome</c> (PROTOCOL.md: 30 s by default).</summary>
    [Range(typeof(TimeSpan), "00:00:05", "00:10:00")]
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A stream silent for this long is closed and the agent shown offline (PROTOCOL.md: 90 s by default). Must be
    /// longer than <see cref="HeartbeatInterval"/>.
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:06", "01:00:00")]
    public TimeSpan OfflineAfter { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long the server waits for the agent's answer to a request sent on its stream, such as
    /// <c>ListDirectory</c> (PROTOCOL.md: 10 s by default).
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:01:00")]
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the server waits for the answer to <c>TestDestination</c>: the agent runs rclone against the
    /// destination, for 45 s at most (PROTOCOL.md: 60 s by default).
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:50", "00:10:00")]
    public TimeSpan DestinationTestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the server waits for <c>GetRepositoryStats</c>: the agent gives <c>restic stats</c> and
    /// <c>rclone about</c> 10 min each (F13).
    /// </summary>
    [Range(typeof(TimeSpan), "00:01:00", "01:00:00")]
    public TimeSpan RepositoryStatsTimeout { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>
    /// How long the server waits for <c>DiscoverDocker</c> (F02): the agent runs <c>docker version</c>, <c>docker ps</c>
    /// and up to 10 <c>docker inspect</c>, 30 s each at most.
    /// </summary>
    [Range(typeof(TimeSpan), "00:01:00", "00:30:00")]
    public TimeSpan DockerDiscoveryTimeout { get; set; } = TimeSpan.FromMinutes(7);

    /// <summary>
    /// How long the server waits for a snapshot reading (07a-1: <c>ListSnapshots</c>, <c>ListSnapshotDirectory</c>,
    /// <c>DiffSnapshots</c>): restic reads the repository's index on the destination; the agent stops it after 4 min 30 s.
    /// </summary>
    [Range(typeof(TimeSpan), "00:01:00", "00:30:00")]
    public TimeSpan SnapshotCommandTimeout { get; set; } = TimeSpan.FromMinutes(5);
}
