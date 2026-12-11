using System.Security.Cryptography;
using BackupHub.Application.Destinations;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Databases;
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

            // Only the instances the job's sources use, of this agent (06a-3): never another job's password.
            var instanceIds = job.Sources.OfType<DatabaseSource>().Select(s => s.InstanceId).ToArray();
            var databasePasswords = new Dictionary<Guid, string>();
            if (instanceIds.Length > 0)
            {
                var stored = await db.DatabaseInstances.AsNoTracking()
                    .Where(i => i.AgentId == agentId && instanceIds.Contains(i.Id) && i.EncryptedPassword != null)
                    .Select(i => new { i.Id, i.EncryptedPassword })
                    .ToListAsync(cancellationToken);
                foreach (var instance in stored)
                {
                    databasePasswords[instance.Id] = protector.Unprotect(DatabasePasswords.Purpose, instance.EncryptedPassword!);
                }
            }

            return new JobSecretsResult(
                JobSecretsOutcome.Granted,
                new JobSecrets(password, remote.Environment, $"rclone:{remote.Root}{repository.Path}", databasePasswords));
        }
        catch (CryptographicException)
        {
            // The Data Protection keys were lost: nothing is readable.
            return new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "keys_unreadable");
        }
    }
}
