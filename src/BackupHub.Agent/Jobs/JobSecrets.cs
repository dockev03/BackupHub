using BackupHub.Agent.Destinations;
using BackupHub.Contracts.V1;
using Grpc.Net.Client;

namespace BackupHub.Agent.Jobs;

/// <summary>Fetches the secrets of a job for a run (<c>GetJobSecrets</c>, mTLS), right before restic starts.</summary>
public interface IJobSecretsClient
{
    /// <exception cref="Grpc.Core.RpcException">The server refused (job of another agent, unusable destination) or is unreachable.</exception>
    Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken);
}

/// <summary>On the channel of the open stream: same certificate, same server.</summary>
public sealed class GrpcJobSecretsClient(GrpcChannel channel) : IJobSecretsClient
{
    /// <summary>The server answers from its database: a short delay is enough.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken) =>
        await new AgentGateway.AgentGatewayClient(channel).GetJobSecretsAsync(
            new GetJobSecretsRequest { JobId = jobId.ToString("D"), RunId = runId.ToString("D") },
            deadline: DateTime.UtcNow.Add(Timeout),
            cancellationToken: cancellationToken);
}

/// <summary>
/// The secrets of a run, validated: a restic password, the rclone variables of the remote and a repository
/// <c>rclone:&lt;remote&gt;</c> on that same remote (SECURITY.md S5). Never logged.
/// </summary>
public sealed class JobSecrets
{
    public const string RepositoryPrefix = "rclone:";

    public const int MaxPasswordLength = 1024;

    private JobSecrets(string password, RcloneSecrets rclone)
    {
        Password = password;
        Rclone = rclone;
    }

    public string Password { get; }

    /// <summary>The rclone variables, and the remote the repository lives on.</summary>
    public RcloneSecrets Rclone { get; }

    /// <summary>The restic repository, <c>rclone:name:path</c>: not secret, passed as an argument.</summary>
    public string Repository => RepositoryPrefix + Rclone.Remote;

    /// <returns>Null when anything does not fit: nothing of the response is used.</returns>
    public static JobSecrets? TryCreate(GetJobSecretsResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var password = response.ResticPassword;
        if (password.Length is 0 or > MaxPasswordLength || password.Contains('\0', StringComparison.Ordinal)
            || !response.Repository.StartsWith(RepositoryPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        // The remote rules (name, then a path that cannot read as an option) apply to what follows "rclone:".
        var rclone = RcloneSecrets.TryCreate(response.RcloneEnv, response.Repository[RepositoryPrefix.Length..]);
        return rclone is null ? null : new JobSecrets(password, rclone);
    }

    /// <summary>Replaces the password and every rclone secret found in <paramref name="text"/> by <c>***</c>.</summary>
    public string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Rclone.Mask(text.Replace(Password, "***", StringComparison.Ordinal));
    }

    public override string ToString() => "JobSecrets { *** }";
}
