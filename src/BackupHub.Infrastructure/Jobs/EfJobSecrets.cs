using System.Security.Cryptography;
using BackupHub.Application.Destinations;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// The secrets of a job for the agent that owns it (S5, S19). The tenant is the certificate's (scope entered by the
/// gateway): another tenant's job is not found, another agent's job is denied the same way. The destination adapter
/// (<see cref="RcloneRemotes"/>) alone knows how the destination maps to rclone.
/// </summary>
internal sealed class EfJobSecrets(BackupHubDbContext db, ITenantDataProtector protector, IDestinationSecrets destinations) : IJobSecrets
{
    public async Task<JobSecretsResult> GetAsync(Guid agentId, Guid jobId, CancellationToken cancellationToken)
    {
        var job = await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId && j.AgentId == agentId, cancellationToken);
        if (job is null)
        {
            return new JobSecretsResult(JobSecretsOutcome.Denied, Reason: "not_this_agent_job");
        }

        var repository = await db.Repositories.AsNoTracking()
            .SingleOrDefaultAsync(r => r.AgentId == agentId && r.DestinationId == job.DestinationId, cancellationToken);
        if (repository is null)
        {
            return new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "repository_missing");
        }

        try
        {
            var destination = await destinations.GetAsync(job.DestinationId, cancellationToken);
            if (destination is null || RcloneRemotes.For(destination) is not { } remote)
            {
                return new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "destination_unusable");
            }

            var password = protector.Unprotect(RepositoryPasswords.Purpose, repository.EncryptedPassword);
            return new JobSecretsResult(
                JobSecretsOutcome.Granted,
                new JobSecrets(password, remote.Environment, $"rclone:{remote.Root}{repository.Path}"));
        }
        catch (CryptographicException)
        {
            // The Data Protection keys were lost: nothing is readable.
            return new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "keys_unreadable");
        }
    }
}
