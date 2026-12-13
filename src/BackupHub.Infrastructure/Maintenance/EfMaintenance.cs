using System.Globalization;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Application.Maintenance;
using BackupHub.Application.Notifications;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Maintenance;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BackupHub.Infrastructure.Maintenance;

/// <summary>
/// <see cref="IMaintenance"/> on EF Core, in the tenant in scope (S19). An operation is recorded before it is sent, so
/// that its events always find it; an operation of the maintenance pass that the agent does not take (offline, busy) is
/// dropped and tried again at a later pass, a manual one is kept as failed with the reason, a deletion goes back to its
/// grace state. Never a secret: the agent asks for the job's secrets itself, under the operation's id.
/// </summary>
internal sealed partial class EfMaintenance(
    BackupHubDbContext db,
    IAgentCommands commands,
    IScheduleSync scheduleSync,
    ITenantContext tenant,
    IAuditLog audit,
    INotificationEvents notifications,
    TimeProvider timeProvider,
    ILogger<EfMaintenance> logger) : IMaintenance
{
    /// <summary>Operations shown per repository or job, newest first.</summary>
    public const int MaxListed = 20;

    internal const string OfflineReason = "The agent is offline.";
    internal const string BusyReason = "The agent is running a backup or another operation.";
    internal const string JobDeletedReason = "The job was deleted.";

    // Integrity (F20).
    public async Task<IReadOnlyList<RepositoryIntegrityDto>> ListIntegrityAsync(CancellationToken cancellationToken)
    {
        var repositories = await db.Repositories.AsNoTracking().OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(cancellationToken);
        var result = new List<RepositoryIntegrityDto>(repositories.Count);
        foreach (var repository in repositories)
        {
            result.Add(await IntegrityOfAsync(repository, cancellationToken));
        }

        return result;
    }

    public async Task<RepositoryIntegrityDto?> GetIntegrityAsync(Guid repositoryId, CancellationToken cancellationToken) =>
        await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == repositoryId, cancellationToken) is { } repository
            ? await IntegrityOfAsync(repository, cancellationToken)
            : null;

    public async Task<MaintenanceResult<IntegritySettings>> SaveIntegritySettingsAsync(Guid repositoryId, IntegritySettingsInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        Require(errors, "enabled", input.Enabled);
        Require(errors, "intervalDays", input.IntervalDays);
        Require(errors, "subsetPercent", input.SubsetPercent);
        Require(errors, "fullMonthly", input.FullMonthly);
        if (errors.Count == 0 && !IntegritySettings.TryValidate(input.IntervalDays!.Value, input.SubsetPercent!.Value, out errors))
        {
            return new MaintenanceResult<IntegritySettings>(MaintenanceOutcome.Invalid, Errors: errors);
        }

        if (errors.Count > 0)
        {
            return new MaintenanceResult<IntegritySettings>(MaintenanceOutcome.Invalid, Errors: errors);
        }

        var settings = new IntegritySettings(input.Enabled!.Value, input.IntervalDays!.Value, input.SubsetPercent!.Value, input.FullMonthly!.Value);
        Repository repository;
        try
        {
            if (await db.Repositories.SingleOrDefaultAsync(r => r.Id == repositoryId, cancellationToken) is not { } found)
            {
                return new MaintenanceResult<IntegritySettings>(MaintenanceOutcome.NotFound);
            }

            repository = found;
            repository.ConfigureIntegrity(settings);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.IntegritySettingsChanged, true)
            {
                UserId = userId,
                AgentId = repository.AgentId,
                Target = repository.Id.ToString(),
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["repositoryId"] = repository.Id.ToString(),
                    ["enabled"] = Bool(settings.Enabled),
                    ["intervalDays"] = Number(settings.IntervalDays),
                    ["subsetPercent"] = Number(settings.SubsetPercent),
                    ["fullMonthly"] = Bool(settings.FullMonthly),
                },
            },
            CancellationToken.None);
        return new MaintenanceResult<IntegritySettings>(MaintenanceOutcome.Started, settings);
    }

    public async Task<MaintenanceResult<IntegrityCheckDto>> StartCheckAsync(Guid repositoryId, Guid? userId, CancellationToken cancellationToken)
    {
        var repository = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repository is null)
        {
            return new MaintenanceResult<IntegrityCheckDto>(MaintenanceOutcome.NotFound);
        }

        if (repository.InitializedAt is null)
        {
            return new MaintenanceResult<IntegrityCheckDto>(MaintenanceOutcome.NotInitialized);
        }

        // Any job of the repository lends its tag and its secrets: the check reads the whole repository.
        var jobId = await db.BackupJobs.AsNoTracking()
            .Where(j => j.AgentId == repository.AgentId && j.DestinationId == repository.DestinationId)
            .OrderBy(j => j.Id).Select(j => (Guid?)j.Id).FirstOrDefaultAsync(cancellationToken);
        if (jobId is null)
        {
            return new MaintenanceResult<IntegrityCheckDto>(MaintenanceOutcome.NoJob);
        }

        if (await db.IntegrityChecks.AnyAsync(
            c => c.RepositoryId == repositoryId && (c.Status == OperationStatus.Pending || c.Status == OperationStatus.Running), cancellationToken))
        {
            return new MaintenanceResult<IntegrityCheckDto>(MaintenanceOutcome.AlreadyActive);
        }

        var now = timeProvider.GetUtcNow();
        var lastFull = await db.IntegrityChecks.AsNoTracking()
            .Where(c => c.RepositoryId == repositoryId && c.Status == OperationStatus.Succeeded && c.ReadDataPercent == 100)
            .MaxAsync(c => (DateTimeOffset?)c.RequestedAt, cancellationToken);
        var percent = repository.Integrity.PercentFor(lastFull, now);
        var trigger = userId is null ? OperationTrigger.Scheduled : OperationTrigger.Manual;
        var check = IntegrityCheck.Request(Guid.CreateVersion7(now), repository.Id, jobId.Value, repository.AgentId, percent, trigger, userId, now);
        await AddAsync(check, cancellationToken);

        var result = await commands.StartMaintenanceAsync(
            tenant.TenantId, check.AgentId, new CheckRepositoryRequest(check.Id, check.JobId, check.ReadDataPercent), cancellationToken);
        var outcome = await SettleAsync(db.IntegrityChecks, check.Id, trigger, result, cancellationToken);
        if (userId is { } user)
        {
            await AuditRequestAsync(AuditAction.IntegrityCheckRequested, user, check.AgentId, check.Id, check.JobId, outcome, result);
        }

        if (outcome.Outcome != MaintenanceOutcome.Started)
        {
            return new MaintenanceResult<IntegrityCheckDto>(outcome.Outcome, AgentMessage: outcome.AgentMessage);
        }

        var stored = await db.IntegrityChecks.AsNoTracking().SingleAsync(c => c.Id == check.Id, cancellationToken);
        return new MaintenanceResult<IntegrityCheckDto>(MaintenanceOutcome.Started, IntegrityCheckDto.From(stored));
    }

    // Restore tests (F23).
    public async Task<JobRestoreTestsDto?> GetRestoreTestsAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return null;
        }

        var tests = await db.RestoreTests.AsNoTracking().Where(t => t.JobId == jobId)
            .OrderByDescending(t => t.RequestedAt).ThenByDescending(t => t.Id).Take(MaxListed).ToListAsync(cancellationToken);
        var lastSuccess = await db.RestoreTests.AsNoTracking().Where(t => t.JobId == jobId && t.Status == OperationStatus.Succeeded)
            .MaxAsync(t => (DateTimeOffset?)t.RequestedAt, cancellationToken);
        var settings = job.RestoreTest;
        DateTimeOffset? next = settings.Enabled && job.Enabled ? lastSuccess?.AddDays(settings.IntervalDays) ?? timeProvider.GetUtcNow() : null;
        return new JobRestoreTestsDto(job.Id, settings, next, [.. tests.Select(RestoreTestDto.From)]);
    }

    public async Task<RestoreTestDto?> GetRestoreTestAsync(Guid testId, CancellationToken cancellationToken) =>
        await db.RestoreTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, cancellationToken) is { } test
            ? RestoreTestDto.From(test)
            : null;

    public async Task<MaintenanceResult<RestoreTestSettings>> SaveRestoreTestSettingsAsync(Guid jobId, RestoreTestSettingsInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        Require(errors, "enabled", input.Enabled);
        Require(errors, "intervalDays", input.IntervalDays);
        Require(errors, "sampleSize", input.SampleSize);
        if (errors.Count > 0 || !RestoreTestSettings.TryValidate(input.IntervalDays!.Value, input.SampleSize!.Value, out errors))
        {
            return new MaintenanceResult<RestoreTestSettings>(MaintenanceOutcome.Invalid, Errors: errors);
        }

        var settings = new RestoreTestSettings(input.Enabled!.Value, input.IntervalDays!.Value, input.SampleSize!.Value);
        BackupJob job;
        try
        {
            if (await db.BackupJobs.SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken) is not { } found)
            {
                return new MaintenanceResult<RestoreTestSettings>(MaintenanceOutcome.NotFound);
            }

            job = found;
            job.ConfigureRestoreTest(settings);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.RestoreTestSettingsChanged, true)
            {
                UserId = userId,
                AgentId = job.AgentId,
                Target = job.Name,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["jobId"] = job.Id.ToString(),
                    ["enabled"] = Bool(settings.Enabled),
                    ["intervalDays"] = Number(settings.IntervalDays),
                    ["sampleSize"] = Number(settings.SampleSize),
                },
            },
            CancellationToken.None);
        return new MaintenanceResult<RestoreTestSettings>(MaintenanceOutcome.Started, settings);
    }

    public async Task<MaintenanceResult<RestoreTestDto>> StartRestoreTestAsync(Guid jobId, Guid? userId, CancellationToken cancellationToken)
    {
        var job = await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return new MaintenanceResult<RestoreTestDto>(MaintenanceOutcome.NotFound);
        }

        var initialized = await db.Repositories.AsNoTracking()
            .AnyAsync(r => r.AgentId == job.AgentId && r.DestinationId == job.DestinationId && r.InitializedAt != null, cancellationToken);
        if (!initialized)
        {
            return new MaintenanceResult<RestoreTestDto>(MaintenanceOutcome.NotInitialized);
        }

        if (await db.RestoreTests.AnyAsync(t => t.JobId == jobId && (t.Status == OperationStatus.Pending || t.Status == OperationStatus.Running), cancellationToken))
        {
            return new MaintenanceResult<RestoreTestDto>(MaintenanceOutcome.AlreadyActive);
        }

        var now = timeProvider.GetUtcNow();
        var trigger = userId is null ? OperationTrigger.Scheduled : OperationTrigger.Manual;
        var test = RestoreTest.Request(Guid.CreateVersion7(now), job.Id, job.AgentId, job.RestoreTestSampleSize, trigger, userId, now);
        await AddAsync(test, cancellationToken);

        var result = await commands.StartMaintenanceAsync(
            tenant.TenantId, test.AgentId, new VerifyRestoreRequest(test.Id, test.JobId, test.SampleSize), cancellationToken);
        var outcome = await SettleAsync(db.RestoreTests, test.Id, trigger, result, cancellationToken);
        if (userId is { } user)
        {
            await AuditRequestAsync(AuditAction.RestoreTestRequested, user, test.AgentId, test.Id, test.JobId, outcome, result);
        }

        if (outcome.Outcome != MaintenanceOutcome.Started)
        {
            return new MaintenanceResult<RestoreTestDto>(outcome.Outcome, AgentMessage: outcome.AgentMessage);
        }

        var stored = await db.RestoreTests.AsNoTracking().SingleAsync(t => t.Id == test.Id, cancellationToken);
        return new MaintenanceResult<RestoreTestDto>(MaintenanceOutcome.Started, RestoreTestDto.From(stored));
    }

    public async Task<MaintenanceResult<bool>> CancelAsync(Guid operationId, Guid userId, CancellationToken cancellationToken)
    {
        MaintenanceOperation? operation = await db.IntegrityChecks.AsNoTracking().SingleOrDefaultAsync(c => c.Id == operationId, cancellationToken);
        operation ??= await db.RestoreTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == operationId, cancellationToken);
        if (operation is null)
        {
            return new MaintenanceResult<bool>(MaintenanceOutcome.NotFound);
        }

        if (!MaintenanceOperation.IsActive(operation.Status))
        {
            return new MaintenanceResult<bool>(MaintenanceOutcome.NotCancellable);
        }

        var result = await commands.CancelRunAsync(tenant.TenantId, operation.AgentId, new CancelRunRequest(operation.Id), cancellationToken);
        var acknowledged = result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true };
        if (result.Failure is not AgentCommandFailure.Offline)
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.MaintenanceCancelRequested, acknowledged)
                {
                    UserId = userId,
                    AgentId = operation.AgentId,
                    Target = operation.Id.ToString(),
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["operationId"] = operation.Id.ToString(),
                        ["jobId"] = operation.JobId.ToString(),
                        ["kind"] = operation is IntegrityCheck ? nameof(MaintenanceKind.IntegrityCheck) : nameof(MaintenanceKind.RestoreTest),
                        ["result"] = Outcome(result),
                    },
                },
                CancellationToken.None);
        }

        if (acknowledged)
        {
            return new MaintenanceResult<bool>(MaintenanceOutcome.Started, true);
        }

        // The agent runs another operation, or none: this one ended meanwhile, its last event is on its way.
        return result.Reply?.Status == AgentReplyStatus.NotFound
            ? new MaintenanceResult<bool>(MaintenanceOutcome.NotCancellable)
            : new MaintenanceResult<bool>(Unanswered(result), AgentMessage: result.Reply?.Message);
    }

    // Deletions (F26, S15).
    public async Task<IReadOnlyList<DeletionRequestDto>> ListDeletionsAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var deletions = await db.DeletionRequests.AsNoTracking().Where(d => d.JobId == jobId)
            .OrderByDescending(d => d.RequestedAt).ThenByDescending(d => d.Id).Take(MaxListed).ToListAsync(cancellationToken);
        return [.. deletions.Select(DeletionRequestDto.From)];
    }

    public async Task<MaintenanceResult<DeletionRequestDto>> ScheduleDeletionAsync(Guid jobId, IReadOnlyList<string>? snapshotIds, Guid userId, CancellationToken cancellationToken)
    {
        if (!DeletionRequest.IsValidSelection(snapshotIds))
        {
            return new MaintenanceResult<DeletionRequestDto>(
                MaintenanceOutcome.Invalid,
                Errors: new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["snapshotIds"] = [$"1 to {DeletionRequest.MaxSnapshots} distinct full snapshot ids (64 lowercase hexadecimal digits)."],
                });
        }

        var job = await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return new MaintenanceResult<DeletionRequestDto>(MaintenanceOutcome.NotFound);
        }

        var protection = await ProtectionAsync(cancellationToken);
        var minimumDays = protection.EffectiveMinimumRetentionDays;
        var outcome = await CheckSnapshotsAsync(job.Id, job.AgentId, snapshotIds!, minimumDays, cancellationToken);
        DeletionRequest? deletion = null;
        if (outcome.Outcome == MaintenanceOutcome.Started)
        {
            var now = timeProvider.GetUtcNow();
            deletion = DeletionRequest.Schedule(
                Guid.CreateVersion7(now), job.Id, job.AgentId, snapshotIds!, minimumDays, TimeSpan.FromHours(protection.EffectiveDeletionGraceHours), userId, now);
            await AddAsync(deletion, cancellationToken);
        }

        if (outcome.Outcome is not MaintenanceOutcome.AgentOffline)
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["jobId"] = job.Id.ToString(),
                ["snapshots"] = Number(snapshotIds!.Count),
                ["result"] = outcome.Outcome.ToString(),
            };
            if (deletion is not null)
            {
                details["deletionId"] = deletion.Id.ToString();
                details["effectiveAt"] = deletion.EffectiveAt.ToString("O", CultureInfo.InvariantCulture);
            }

            await audit.WriteAsync(
                new AuditEvent(AuditAction.SnapshotDeletionRequested, deletion is not null) { UserId = userId, AgentId = job.AgentId, Target = job.Name, Details = details },
                CancellationToken.None);
        }

        if (deletion is not null)
        {
            // Told at once, during the grace period: someone who did not ask for it can still cancel it (F26).
            var model = await OperationModelAsync(deletion, cancellationToken) with
            {
                SnapshotCount = deletion.SnapshotIds.Count,
                EffectiveAt = deletion.EffectiveAt,
            };
            await notifications.PublishAsync(
                new NotificationOccurrence(NotificationEvent.DeletionRequested, SubjectKeys.Job(job.Id), $"deletion:{deletion.Id:N}", job.AgentId, job.Id, model),
                CancellationToken.None);
        }

        return deletion is null
            ? new MaintenanceResult<DeletionRequestDto>(outcome.Outcome, AgentMessage: outcome.AgentMessage)
            : new MaintenanceResult<DeletionRequestDto>(MaintenanceOutcome.Started, DeletionRequestDto.From(deletion));
    }

    public async Task<MaintenanceResult<DeletionRequestDto>> CancelDeletionAsync(Guid deletionId, Guid userId, CancellationToken cancellationToken)
    {
        DeletionRequest deletion;
        bool cancelled;
        try
        {
            if (await db.DeletionRequests.SingleOrDefaultAsync(d => d.Id == deletionId, cancellationToken) is not { } found)
            {
                return new MaintenanceResult<DeletionRequestDto>(MaintenanceOutcome.NotFound);
            }

            deletion = found;
            cancelled = deletion.Cancel(userId, timeProvider.GetUtcNow());
            if (cancelled)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.SnapshotDeletionCancelled, cancelled)
            {
                UserId = userId,
                AgentId = deletion.AgentId,
                Target = deletion.Id.ToString(),
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["deletionId"] = deletion.Id.ToString(),
                    ["jobId"] = deletion.JobId.ToString(),
                    ["status"] = deletion.Status.ToString(),
                },
            },
            CancellationToken.None);
        return cancelled
            ? new MaintenanceResult<DeletionRequestDto>(MaintenanceOutcome.Started, DeletionRequestDto.From(deletion))
            : new MaintenanceResult<DeletionRequestDto>(MaintenanceOutcome.NotCancellable);
    }

    // Protection (S15).
    public async Task<ProtectionSettingsDto> GetProtectionAsync(CancellationToken cancellationToken) =>
        ToDto(await ProtectionAsync(cancellationToken));

    public async Task<MaintenanceResult<ProtectionSettingsDto>> SaveProtectionAsync(ProtectionSettingsInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ProtectionSettings.TryValidate(input.MinimumRetentionDays, input.DeletionGraceHours, out var errors))
        {
            return new MaintenanceResult<ProtectionSettingsDto>(MaintenanceOutcome.Invalid, Errors: errors);
        }

        ProtectionSettings settings;
        int previousMinimum;
        try
        {
            var stored = await db.ProtectionSettings.SingleOrDefaultAsync(cancellationToken);
            settings = stored ?? ProtectionSettings.Create(tenant.TenantId);
            previousMinimum = settings.EffectiveMinimumRetentionDays;
            if (stored is null)
            {
                db.ProtectionSettings.Add(settings);
            }

            settings.Apply(input.MinimumRetentionDays, input.DeletionGraceHours, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var unlock = ProtectionSettings.Unlocks(input.MinimumRetentionDays, input.DeletionGraceHours);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.ProtectionSettingsChanged, true)
            {
                UserId = userId,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["minimumRetentionDays"] = Number(settings.EffectiveMinimumRetentionDays),
                    ["deletionGraceHours"] = Number(settings.EffectiveDeletionGraceHours),
                    ["unlock"] = Bool(unlock),
                },
            },
            CancellationToken.None);
        if (unlock)
        {
            LogUnlocked(logger, tenant.TenantId, settings.EffectiveMinimumRetentionDays, settings.EffectiveDeletionGraceHours);
        }

        if (settings.EffectiveMinimumRetentionDays != previousMinimum)
        {
            // Every retention keeps the snapshots younger than the minimum: the agents get it with their schedule.
            var agents = await db.Agents.AsNoTracking().Where(a => a.Status == AgentStatus.Active).Select(a => a.Id).ToListAsync(cancellationToken);
            foreach (var agentId in agents)
            {
                scheduleSync.Request(tenant.TenantId, agentId);
            }
        }

        return new MaintenanceResult<ProtectionSettingsDto>(MaintenanceOutcome.Started, ToDto(settings));
    }

    public async Task<int> MinimumRetentionDaysAsync(CancellationToken cancellationToken) =>
        (await ProtectionAsync(cancellationToken)).EffectiveMinimumRetentionDays;

    // Maintenance pass.
    public async Task<int> RunDueAsync(CancellationToken cancellationToken)
    {
        var sent = await SendDueDeletionsAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();

        var repositories = await db.Repositories.AsNoTracking().Where(r => r.InitializedAt != null && r.IntegrityEnabled).ToListAsync(cancellationToken);
        foreach (var repository in repositories)
        {
            var checks = db.IntegrityChecks.AsNoTracking().Where(c => c.RepositoryId == repository.Id);
            var lastSuccess = await checks.Where(c => c.Status == OperationStatus.Succeeded).MaxAsync(c => (DateTimeOffset?)c.RequestedAt, cancellationToken);
            var lastAttempt = await checks.MaxAsync(c => (DateTimeOffset?)c.RequestedAt, cancellationToken);
            var active = await checks.AnyAsync(c => c.Status == OperationStatus.Pending || c.Status == OperationStatus.Running, cancellationToken);
            if (MaintenanceSchedule.IsDue(true, repository.IntegrityIntervalDays, lastSuccess, lastAttempt, active, now)
                && (await StartCheckAsync(repository.Id, null, cancellationToken)).Outcome == MaintenanceOutcome.Started)
            {
                sent++;
            }
        }

        var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.Enabled && j.RestoreTestEnabled).ToListAsync(cancellationToken);
        foreach (var job in jobs)
        {
            var tests = db.RestoreTests.AsNoTracking().Where(t => t.JobId == job.Id);
            var lastSuccess = await tests.Where(t => t.Status == OperationStatus.Succeeded).MaxAsync(t => (DateTimeOffset?)t.RequestedAt, cancellationToken);
            var lastAttempt = await tests.MaxAsync(t => (DateTimeOffset?)t.RequestedAt, cancellationToken);
            var active = await tests.AnyAsync(t => t.Status == OperationStatus.Pending || t.Status == OperationStatus.Running, cancellationToken);
            if (MaintenanceSchedule.IsDue(true, job.RestoreTestIntervalDays, lastSuccess, lastAttempt, active, now)
                && (await StartRestoreTestAsync(job.Id, null, cancellationToken)).Outcome == MaintenanceOutcome.Started)
            {
                sent++;
            }
        }

        return sent;
    }

    // Agent's news.
    public async Task<RunEventOutcome> RecordEventAsync(Guid agentId, MaintenanceEvent maintenanceEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(maintenanceEvent);
        MaintenanceOperation? ended = null;
        try
        {
            MaintenanceOperation? operation = maintenanceEvent.Kind switch
            {
                MaintenanceKind.IntegrityCheck => await db.IntegrityChecks.SingleOrDefaultAsync(c => c.Id == maintenanceEvent.OperationId, cancellationToken),
                MaintenanceKind.RestoreTest => await db.RestoreTests.SingleOrDefaultAsync(t => t.Id == maintenanceEvent.OperationId, cancellationToken),
                _ => await db.DeletionRequests.SingleOrDefaultAsync(d => d.Id == maintenanceEvent.OperationId, cancellationToken),
            };
            if (operation is null || !operation.Matches(maintenanceEvent.JobId, agentId))
            {
                return RunEventOutcome.Refused;
            }

            var now = timeProvider.GetUtcNow();
            var at = JobRun.EventTime(maintenanceEvent.TimestampUnixMs, now);
            var changed = maintenanceEvent.Status == OperationStatus.Running
                ? operation.Status != OperationStatus.Running && operation.Seen(at, now)
                : operation switch
                {
                    IntegrityCheck check => check.Finish(maintenanceEvent.Status, at, maintenanceEvent.DurationMs, maintenanceEvent.Message, maintenanceEvent.Integrity, now),
                    RestoreTest test => test.Finish(maintenanceEvent.Status, at, maintenanceEvent.DurationMs, maintenanceEvent.Message, maintenanceEvent.RestoreTest, now),
                    DeletionRequest deletion => deletion.Finish(maintenanceEvent.Status, at, maintenanceEvent.DurationMs, maintenanceEvent.Message, now),
                    _ => false,
                };
            if (!changed)
            {
                return RunEventOutcome.Unchanged;
            }

            await db.SaveChangesAsync(cancellationToken);
            if (MaintenanceOperation.IsFinal(operation.Status))
            {
                ended = operation;
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        if (ended is not null)
        {
            await AuditFinishedAsync(agentId, ended);
            await NotifyFinishedAsync(ended, cancellationToken);
        }

        return RunEventOutcome.Recorded;
    }

    public async Task<bool> ReportRunningAsync(Guid agentId, Guid operationId, CancellationToken cancellationToken)
    {
        try
        {
            MaintenanceOperation? operation = await db.IntegrityChecks.SingleOrDefaultAsync(c => c.Id == operationId && c.AgentId == agentId, cancellationToken);
            operation ??= await db.RestoreTests.SingleOrDefaultAsync(t => t.Id == operationId && t.AgentId == agentId, cancellationToken);
            operation ??= await db.DeletionRequests.SingleOrDefaultAsync(d => d.Id == operationId && d.AgentId == agentId, cancellationToken);
            if (operation is null)
            {
                return false;
            }

            var now = timeProvider.GetUtcNow();
            if (operation.Seen(now, now))
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            return true;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>One statement per table with the rule of <see cref="MaintenanceOperation.MarkLostIfSilent"/>: an end recorded meanwhile wins.</summary>
    public async Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = silentSince.ToUniversalTime();
        var lost = await db.IntegrityChecks
            .Where(c => (c.Status == OperationStatus.Pending || c.Status == OperationStatus.Running) && c.LastSeenAt < cutoff)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, OperationStatus.Lost).SetProperty(c => c.FinishedAt, now), cancellationToken);
        lost += await db.RestoreTests
            .Where(t => (t.Status == OperationStatus.Pending || t.Status == OperationStatus.Running) && t.LastSeenAt < cutoff)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, OperationStatus.Lost).SetProperty(t => t.FinishedAt, now), cancellationToken);
        lost += await db.DeletionRequests
            .Where(d => (d.Status == OperationStatus.Pending || d.Status == OperationStatus.Running) && d.LastSeenAt < cutoff)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, OperationStatus.Lost).SetProperty(d => d.FinishedAt, now), cancellationToken);
        return lost;
    }

    public async Task<bool> IsOperationAsync(Guid agentId, Guid operationId, CancellationToken cancellationToken) =>
        await db.IntegrityChecks.AnyAsync(c => c.Id == operationId && c.AgentId == agentId, cancellationToken)
        || await db.RestoreTests.AnyAsync(t => t.Id == operationId && t.AgentId == agentId, cancellationToken)
        || await db.DeletionRequests.AnyAsync(d => d.Id == operationId && d.AgentId == agentId, cancellationToken);

    private static void Require<T>(Dictionary<string, string[]> errors, string field, T? value)
        where T : struct
    {
        if (value is null)
        {
            errors[field] = ["Required."];
        }
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static ProtectionSettingsDto ToDto(ProtectionSettings settings) => new(
        settings.MinimumRetentionDays,
        settings.DeletionGraceHours,
        settings.EffectiveMinimumRetentionDays,
        settings.EffectiveDeletionGraceHours,
        settings.UpdatedAt == default ? null : settings.UpdatedAt);

    /// <summary>The audit's word for what the agent said.</summary>
    private static string Outcome(AgentCommandResult result) =>
        result.Reply is { } reply ? reply.Status.ToString() : result.Failure.ToString();

    private static MaintenanceOutcome Unanswered(AgentCommandResult result) => result.Failure switch
    {
        AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => MaintenanceOutcome.AgentOffline,
        AgentCommandFailure.None when result.Reply?.Status == AgentReplyStatus.Busy => MaintenanceOutcome.AgentBusy,
        _ => MaintenanceOutcome.AgentFailed,
    };

    private static string Reason(AgentCommandResult result) => Unanswered(result) switch
    {
        MaintenanceOutcome.AgentOffline => OfflineReason,
        MaintenanceOutcome.AgentBusy => BusyReason,
        _ => result.Reply is { Message.Length: > 0 } reply
            ? reply.Message
            : $"The agent did not take the operation ({Outcome(result)}).",
    };

    private async Task<ProtectionSettings> ProtectionAsync(CancellationToken cancellationToken) =>
        await db.ProtectionSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? ProtectionSettings.Create(tenant.TenantId);

    private async Task<RepositoryIntegrityDto> IntegrityOfAsync(Repository repository, CancellationToken cancellationToken)
    {
        var checks = await db.IntegrityChecks.AsNoTracking().Where(c => c.RepositoryId == repository.Id)
            .OrderByDescending(c => c.RequestedAt).ThenByDescending(c => c.Id).Take(MaxListed).ToListAsync(cancellationToken);
        var last = checks.FirstOrDefault(c => c.Status is OperationStatus.Succeeded or OperationStatus.Failed or OperationStatus.Lost);
        var health = last switch
        {
            null => "unknown",
            { Status: OperationStatus.Succeeded, Damaged: true } => "damaged",
            { Status: OperationStatus.Succeeded } => "healthy",
            _ => "failed",
        };
        var settings = repository.Integrity;
        var lastSuccess = await db.IntegrityChecks.AsNoTracking().Where(c => c.RepositoryId == repository.Id && c.Status == OperationStatus.Succeeded)
            .MaxAsync(c => (DateTimeOffset?)c.RequestedAt, cancellationToken);
        DateTimeOffset? next = settings.Enabled && repository.InitializedAt is not null
            ? lastSuccess?.AddDays(settings.IntervalDays) ?? timeProvider.GetUtcNow()
            : null;
        return new RepositoryIntegrityDto(
            repository.Id, repository.AgentId, repository.DestinationId, repository.InitializedAt is not null, settings, health, next,
            [.. checks.Select(IntegrityCheckDto.From)]);
    }

    private async Task AddAsync(MaintenanceOperation operation, CancellationToken cancellationToken)
    {
        db.Add(operation);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// After the agent's answer: accepted, nothing to do (its events follow); not taken, a scheduled operation is dropped
    /// (tried again at a later pass) and a manual one kept as failed with the reason.
    /// </summary>
    private async Task<MaintenanceResult<bool>> SettleAsync<T>(DbSet<T> set, Guid id, OperationTrigger trigger, AgentCommandResult result, CancellationToken cancellationToken)
        where T : MaintenanceOperation
    {
        if (result.Reply is { Status: AgentReplyStatus.Ok, RunId: { } runId } && runId == id)
        {
            return new MaintenanceResult<bool>(MaintenanceOutcome.Started, true);
        }

        var outcome = Unanswered(result);
        try
        {
            var operation = await set.SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
            if (operation is not null && operation.Status == OperationStatus.Pending)
            {
                if (trigger == OperationTrigger.Scheduled)
                {
                    set.Remove(operation);
                }
                else
                {
                    operation.MarkNotStarted(Reason(result), timeProvider.GetUtcNow());
                }

                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        if (outcome == MaintenanceOutcome.AgentFailed)
        {
            LogNotTaken(logger, id, Outcome(result));
        }

        return new MaintenanceResult<bool>(outcome, AgentMessage: result.Reply?.Message);
    }

    /// <summary>The job's agent lists its snapshots: each one to delete must be there, and older than the minimum age (S15).</summary>
    private async Task<MaintenanceResult<bool>> CheckSnapshotsAsync(Guid jobId, Guid agentId, IReadOnlyList<string> snapshotIds, int minimumDays, CancellationToken cancellationToken)
    {
        var result = await commands.ReadSnapshotsAsync(tenant.TenantId, agentId, new ListSnapshotsRequest(jobId), cancellationToken);
        if (result.Reply is not { } reply)
        {
            return new MaintenanceResult<bool>(Unanswered(result));
        }

        if (reply.Status == AgentReplyStatus.NotFound)
        {
            // No run created the repository yet: the job has no snapshot.
            return new MaintenanceResult<bool>(MaintenanceOutcome.SnapshotUnknown);
        }

        if (reply is not { Status: AgentReplyStatus.Ok, Snapshots: { } list })
        {
            return new MaintenanceResult<bool>(Unanswered(result), AgentMessage: reply.Message);
        }

        var known = list.Snapshots.ToDictionary(s => s.Id, s => s.Time, StringComparer.Ordinal);
        if (!snapshotIds.All(known.ContainsKey))
        {
            return new MaintenanceResult<bool>(MaintenanceOutcome.SnapshotUnknown);
        }

        var youngest = timeProvider.GetUtcNow() - TimeSpan.FromDays(minimumDays);
        return snapshotIds.Any(id => known[id] > youngest)
            ? new MaintenanceResult<bool>(MaintenanceOutcome.SnapshotTooRecent)
            : new MaintenanceResult<bool>(MaintenanceOutcome.Started, true);
    }

    /// <summary>The deletions past their grace period go to their agent, which checks again the job and the age (S15).</summary>
    private async Task<int> SendDueDeletionsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var due = await db.DeletionRequests.AsNoTracking()
            .Where(d => d.Status == OperationStatus.Scheduled && d.EffectiveAt <= now).OrderBy(d => d.EffectiveAt).Select(d => d.Id).ToListAsync(cancellationToken);
        if (due.Count == 0)
        {
            return 0;
        }

        var minimumDays = await MinimumRetentionDaysAsync(cancellationToken);
        var sent = 0;
        foreach (var id in due)
        {
            if (await SendDeletionAsync(id, minimumDays, cancellationToken))
            {
                sent++;
            }
        }

        return sent;
    }

    private async Task<bool> SendDeletionAsync(Guid deletionId, int minimumDays, CancellationToken cancellationToken)
    {
        DeletionRequest deletion;
        var jobExists = false;
        try
        {
            if (await db.DeletionRequests.SingleOrDefaultAsync(d => d.Id == deletionId, cancellationToken) is not { } found)
            {
                return false;
            }

            deletion = found;
            jobExists = await db.BackupJobs.AnyAsync(j => j.Id == deletion.JobId && j.AgentId == deletion.AgentId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            if (!deletion.MarkSent(now))
            {
                // Cancelled meanwhile.
                return false;
            }

            if (!jobExists)
            {
                deletion.MarkNotStarted(JobDeletedReason, now);
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        if (!jobExists)
        {
            await AuditSentAsync(deletion, false, JobDeletedReason);
            return false;
        }

        var request = new ForgetSnapshotsRequest(deletion.Id, deletion.JobId, [.. deletion.SnapshotIds], Math.Max(minimumDays, ProtectionSettings.MinRetentionDays));
        var result = await commands.StartMaintenanceAsync(tenant.TenantId, deletion.AgentId, request, cancellationToken);
        var accepted = result.Reply is { Status: AgentReplyStatus.Ok, RunId: { } runId } && runId == deletion.Id;
        var outcome = Unanswered(result);
        if (!accepted)
        {
            try
            {
                if (await db.DeletionRequests.SingleOrDefaultAsync(d => d.Id == deletionId, cancellationToken) is { Status: OperationStatus.Pending } pending)
                {
                    // Offline or busy: kept, sent at a later pass. Refused: failed with the agent's reason.
                    if (outcome is MaintenanceOutcome.AgentOffline or MaintenanceOutcome.AgentBusy)
                    {
                        pending.Postpone();
                    }
                    else
                    {
                        pending.MarkNotStarted(Reason(result), timeProvider.GetUtcNow());
                    }

                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        if (accepted || outcome == MaintenanceOutcome.AgentFailed)
        {
            await AuditSentAsync(deletion, accepted, Outcome(result));
        }

        return accepted;
    }

    private Task AuditSentAsync(DeletionRequest deletion, bool success, string result) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.SnapshotDeletionSent, success)
            {
                AgentId = deletion.AgentId,
                Target = deletion.Id.ToString(),
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["deletionId"] = deletion.Id.ToString(),
                    ["jobId"] = deletion.JobId.ToString(),
                    ["snapshots"] = Number(deletion.SnapshotIds.Count),
                    ["result"] = result,
                },
            },
            CancellationToken.None);

    private async Task AuditRequestAsync(
        AuditAction action,
        Guid userId,
        Guid agentId,
        Guid operationId,
        Guid jobId,
        MaintenanceResult<bool> outcome,
        AgentCommandResult result)
    {
        if (result.Failure is AgentCommandFailure.Offline)
        {
            return;
        }

        await audit.WriteAsync(
            new AuditEvent(action, outcome.Outcome == MaintenanceOutcome.Started)
            {
                UserId = userId,
                AgentId = agentId,
                Target = operationId.ToString(),
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["operationId"] = operationId.ToString(),
                    ["jobId"] = jobId.ToString(),
                    ["result"] = Outcome(result),
                },
            },
            CancellationToken.None);
    }

    private Task AuditFinishedAsync(Guid agentId, MaintenanceOperation ended)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operationId"] = ended.Id.ToString(),
            ["jobId"] = ended.JobId.ToString(),
            ["trigger"] = ended.Trigger.ToString(),
            ["status"] = ended.Status.ToString(),
        };
        AuditAction action;
        var success = ended.Status == OperationStatus.Succeeded;
        switch (ended)
        {
            case IntegrityCheck check:
                action = AuditAction.IntegrityCheckFinished;
                details["repositoryId"] = check.RepositoryId.ToString();
                details["readDataPercent"] = Number(check.ReadDataPercent);
                if (check.Damaged is { } damaged)
                {
                    details["damaged"] = Bool(damaged);
                    success &= !damaged;
                }

                break;
            case RestoreTest test:
                action = AuditAction.RestoreTestFinished;
                if (test.Passed is { } passed)
                {
                    details["passed"] = Bool(passed);
                    success &= passed;
                }

                break;
            default:
                action = AuditAction.SnapshotDeletionFinished;
                details["snapshots"] = Number(((DeletionRequest)ended).SnapshotIds.Count);
                break;
        }

        return audit.WriteAsync(new AuditEvent(action, success) { AgentId = agentId, Target = ended.Id.ToString(), Details = details }, CancellationToken.None);
    }

    /// <summary>A failed integrity check (damage found, or could not run) or restore test (difference, or could not run).</summary>
    private async Task NotifyFinishedAsync(MaintenanceOperation ended, CancellationToken cancellationToken)
    {
        var (notificationEvent, subject) = ended switch
        {
            IntegrityCheck check when check.Damaged == true || check.Status == OperationStatus.Failed =>
                (NotificationEvent.IntegrityFailed, SubjectKeys.Repository(check.RepositoryId)),
            RestoreTest test when test.Passed == false || test.Status == OperationStatus.Failed =>
                (NotificationEvent.RestoreTestFailed, SubjectKeys.Job(test.JobId)),
            _ => ((NotificationEvent?)null, string.Empty),
        };
        if (notificationEvent is not { } kind)
        {
            return;
        }

        var model = await OperationModelAsync(ended, cancellationToken);
        await notifications.PublishAsync(
            new NotificationOccurrence(kind, subject, $"operation:{ended.Id:N}", ended.AgentId, ended.JobId, model with { FinishedAt = ended.FinishedAt, Error = ended.Message }),
            CancellationToken.None);
    }

    private async Task<NotificationModel> OperationModelAsync(MaintenanceOperation operation, CancellationToken cancellationToken)
    {
        var jobName = await db.BackupJobs.AsNoTracking().Where(j => j.Id == operation.JobId).Select(j => j.Name).SingleOrDefaultAsync(cancellationToken);
        var agentName = await db.Agents.AsNoTracking().Where(a => a.Id == operation.AgentId).Select(a => a.Name).SingleOrDefaultAsync(cancellationToken);
        return new NotificationModel { JobId = operation.JobId, JobName = jobName, AgentId = operation.AgentId, AgentName = agentName, OperationId = operation.Id };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operation {OperationId} not taken by its agent: {Outcome}")]
    private static partial void LogNotTaken(ILogger logger, Guid operationId, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deletion protection of tenant {TenantId} lowered below its defaults: {MinimumDays} days, {GraceHours} hours of grace")]
    private static partial void LogUnlocked(ILogger logger, Guid tenantId, int minimumDays, int graceHours);
}
