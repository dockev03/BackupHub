using BackupHub.Agent.Destinations;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;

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
/// Fetches the secrets of a database restore (<c>GetRestoreSecrets</c>, 06b): granted by the server only while the
/// restore it sent waits or runs. Never cached: a restore needs the server anyway.
/// </summary>
public interface IRestoreSecretsClient
{
    /// <exception cref="Grpc.Core.RpcException">The server refused (no such restore pending for this agent) or is unreachable.</exception>
    Task<GetJobSecretsResponse> GetAsync(Guid restoreId, CancellationToken cancellationToken);
}

/// <summary>On the channel of the stream the restore came from.</summary>
public sealed class GrpcRestoreSecretsClient(GrpcChannel channel) : IRestoreSecretsClient
{
    public async Task<GetJobSecretsResponse> GetAsync(Guid restoreId, CancellationToken cancellationToken) =>
        await new AgentGateway.AgentGatewayClient(channel).GetRestoreSecretsAsync(
            new GetRestoreSecretsRequest { RestoreId = restoreId.ToString("D") },
            deadline: DateTime.UtcNow.Add(GrpcJobSecretsClient.Timeout),
            cancellationToken: cancellationToken);
}

/// <summary>
/// For the runs the agent starts itself (scheduled, 05a-2): the channel of the stream open now, if any. Without one the
/// call fails with <c>UNAVAILABLE</c>; <see cref="CachingJobSecretsClient"/> then falls back on the encrypted local
/// cache (05a-3).
/// </summary>
public sealed class CurrentJobSecretsClient : IJobSecretsClient
{
    private readonly Lock _gate = new();
    private IJobSecretsClient? _current;

    /// <summary>Uses <paramref name="client"/> until the returned handle is disposed (the stream ends).</summary>
    public IDisposable Attach(IJobSecretsClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        lock (_gate)
        {
            _current = client;
        }

        return new Detach(this, client);
    }

    public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
    {
        IJobSecretsClient? current;
        lock (_gate)
        {
            current = _current;
        }

        return current?.GetAsync(jobId, runId, cancellationToken)
            ?? throw new RpcException(new Status(StatusCode.Unavailable, "The agent is not connected to the server."));
    }

    private sealed class Detach(CurrentJobSecretsClient owner, IJobSecretsClient client) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                // A newer stream may have attached already.
                if (ReferenceEquals(owner._current, client))
                {
                    owner._current = null;
                }
            }
        }
    }
}

/// <summary>
/// Feeds and uses <see cref="JobSecretCache"/> (ADR-0005): a valid answer of the server is kept for the job; when the
/// server cannot be reached (<c>UNAVAILABLE</c>, <c>DEADLINE_EXCEEDED</c>, no stream), the kept secrets are used. A
/// refusal (<c>PERMISSION_DENIED</c>: the job is no longer this agent's; <c>FAILED_PRECONDITION</c>: unusable
/// destination) drops them and is reported as is: the cache never overrides an answer of the server.
/// </summary>
public sealed partial class CachingJobSecretsClient(IJobSecretsClient inner, JobSecretCache cache, ILogger<CachingJobSecretsClient> logger) : IJobSecretsClient
{
    public async Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
    {
        GetJobSecretsResponse response;
        try
        {
            response = await inner.GetAsync(jobId, runId, cancellationToken);
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested
            && e.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
        {
            if (cache.TryGet(jobId) is { } cached)
            {
                LogFromCache(logger, jobId, runId);
                return cached;
            }

            LogNoCache(logger, jobId, runId);
            throw;
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.PermissionDenied or StatusCode.FailedPrecondition)
        {
            cache.Remove(jobId);
            throw;
        }

        // Only what a run would accept is kept: the executor checks the answer again.
        if (JobSecrets.TryCreate(response) is not null)
        {
            try
            {
                if (cache.Store(jobId, response))
                {
                    LogCached(logger, jobId);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                LogCacheFailed(logger, jobId, e);
            }
        }

        return response;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} of job {JobId}: server unreachable, secrets from the local cache")]
    private static partial void LogFromCache(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} of job {JobId}: server unreachable and no cached secrets")]
    private static partial void LogNoCache(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Secrets of job {JobId} cached")]
    private static partial void LogCached(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Secrets of job {JobId} could not be cached")]
    private static partial void LogCacheFailed(ILogger logger, Guid jobId, Exception exception);
}

/// <summary>
/// The secrets of a run, validated: a restic password, the rclone variables of the remote and a repository
/// <c>rclone:&lt;remote&gt;</c> on that same remote (SECURITY.md S5). Never logged.
/// </summary>
public sealed class JobSecrets
{
    public const string RepositoryPrefix = "rclone:";

    public const int MaxPasswordLength = 1024;

    /// <summary>At most one stored password per database source of a job.</summary>
    public const int MaxDatabasePasswords = 64;

    private JobSecrets(string password, RcloneSecrets rclone, IReadOnlyDictionary<Guid, string> databasePasswords)
    {
        Password = password;
        Rclone = rclone;
        DatabasePasswords = databasePasswords;
    }

    public string Password { get; }

    /// <summary>The stored passwords of the job's database instances, by instance id (06a-3).</summary>
    public IReadOnlyDictionary<Guid, string> DatabasePasswords { get; }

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
        if (rclone is null || response.DatabasePasswords.Count > MaxDatabasePasswords)
        {
            return null;
        }

        var databasePasswords = new Dictionary<Guid, string>();
        foreach (var (instanceId, databasePassword) in response.DatabasePasswords)
        {
            if (!Guid.TryParse(instanceId, out var id) || id == Guid.Empty || !Databases.DatabaseTarget.IsPassword(databasePassword))
            {
                return null;
            }

            databasePasswords[id] = databasePassword;
        }

        return new JobSecrets(password, rclone, databasePasswords);
    }

    /// <summary>Replaces the passwords and every rclone secret found in <paramref name="text"/> by <c>***</c>.</summary>
    public string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var masked = text.Replace(Password, "***", StringComparison.Ordinal);
        foreach (var databasePassword in DatabasePasswords.Values)
        {
            masked = masked.Replace(databasePassword, "***", StringComparison.Ordinal);
        }

        return Rclone.Mask(masked);
    }

    public override string ToString() => "JobSecrets { *** }";
}
