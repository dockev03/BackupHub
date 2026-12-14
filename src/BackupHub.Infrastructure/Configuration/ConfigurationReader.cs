using System.Globalization;
using System.Text.Json;
using BackupHub.Application.Configuration;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Branding;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Databases;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Configuration;

/// <summary>
/// Reads the configuration of the tenant in scope (S19: global filters) into the export format, sorted by identifier
/// so that two reads of the same state give the same payload. Secrets are decrypted only when asked; a key that no
/// longer decrypts them throws <see cref="System.Security.Cryptography.CryptographicException"/>.
/// </summary>
internal sealed class ConfigurationReader(BackupHubDbContext db, ITenantDataProtector protector)
{
    public async Task<ConfigurationPayload> ReadAsync(bool includeSecrets, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var labels = await db.AgentLabels.AsNoTracking().OrderBy(l => l.Id).ToListAsync(cancellationToken);
        var assignments = await db.AgentLabelAssignments.AsNoTracking().ToListAsync(cancellationToken);
        var destinations = await db.Destinations.AsNoTracking().OrderBy(d => d.Id).ToListAsync(cancellationToken);
        var repositories = await db.Repositories.AsNoTracking().OrderBy(r => r.Id).ToListAsync(cancellationToken);
        var instances = await db.DatabaseInstances.AsNoTracking().OrderBy(i => i.Id).ToListAsync(cancellationToken);
        var jobs = await db.BackupJobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync(cancellationToken);
        var alerts = await JobAlertRules.LoadAsync(db, [.. jobs.Select(j => j.Id)], cancellationToken);
        var templates = await db.JobTemplates.AsNoTracking().OrderBy(t => t.Id).ToListAsync(cancellationToken);
        var channels = await db.NotificationChannels.AsNoTracking().OrderBy(c => c.Id).ToListAsync(cancellationToken);
        var rules = await db.NotificationRules.AsNoTracking().Where(r => r.OwnerJobId == null).OrderBy(r => r.Id).ToListAsync(cancellationToken);
        var messages = await db.MessageTemplates.AsNoTracking().ToListAsync(cancellationToken);
        var notificationSettings = await db.NotificationSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var email = await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var thresholds = await db.AlertThresholds.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var brand = await db.BrandSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var assets = await db.BrandAssets.AsNoTracking().OrderBy(a => a.Slot).ToListAsync(cancellationToken);

        var referenced = assignments.Select(a => a.AgentId)
            .Concat(repositories.Select(r => r.AgentId))
            .Concat(instances.Select(i => i.AgentId))
            .Concat(jobs.Select(j => j.AgentId))
            .Concat(rules.SelectMany(r => r.Filter.AgentIds))
            .ToHashSet();
        var agents = await db.Agents.AsNoTracking().Where(a => referenced.Contains(a.Id)).OrderBy(a => a.Id).ToListAsync(cancellationToken);

        var overrides = brand?.GetOverrides() ?? new Dictionary<string, string>();
        return new ConfigurationPayload
        {
            ExportedAt = now.ToUniversalTime(),
            IncludesSecrets = includeSecrets,
            Brand = overrides.Count == 0 && assets.Count == 0
                ? null
                : new BrandExport(
                    new SortedDictionary<string, string>(overrides.ToDictionary(), StringComparer.Ordinal),
                    [.. assets.Select(a => new BrandAssetExport(a.Slot.Name(), a.Data))]),
            Agents = [.. agents.Select(a => new AgentReference(a.Id, a.Name, a.Hostname))],
            Labels = [.. labels.Select(l => new LabelExport(
                l.Id,
                KindName(l.Kind),
                l.Name,
                l.Color,
                [.. assignments.Where(a => a.LabelId == l.Id).Select(a => a.AgentId).Order()]))],
            Destinations = [.. destinations.Select(d => new DestinationExport(
                d.Id,
                d.Name,
                d.RootFolder,
                includeSecrets ? DestinationSecrets(d.EncryptedRcloneConfig) : null))],
            Repositories = [.. repositories.Select(r => new RepositoryExport(
                r.Id,
                r.AgentId,
                r.DestinationId,
                r.Path,
                includeSecrets ? protector.Unprotect(RepositoryPasswords.Purpose, r.EncryptedPassword) : null,
                r.InitializedAt,
                new IntegrityExport(r.IntegrityEnabled, r.IntegrityIntervalDays, r.IntegritySubsetPercent, r.IntegrityFullMonthly)))],
            DatabaseInstances = [.. instances.Select(i => new DatabaseInstanceExport(
                i.Id,
                i.AgentId,
                InstanceInput(i),
                includeSecrets && i.EncryptedPassword is { } password ? protector.Unprotect(DatabasePasswords.Purpose, password) : null,
                i.HasStoredPassword))],
            Jobs = [.. jobs.Select(j => new JobExport(
                j.Id,
                j.AgentId,
                j.DestinationId,
                JobInput(j, JobAlertRules.Dto(alerts.TryGetValue(j.Id, out var a) ? a : null, j.AlertLateAfterHours)),
                new RestoreTestExport(j.RestoreTestEnabled, j.RestoreTestIntervalDays, j.RestoreTestSampleSize)))],
            JobTemplates = [.. templates.Select(t => new JobTemplateExport(t.Id, new JobTemplateInput(t.Name, t.Description, [.. t.Parameters], t.Definition)))],
            Channels = [.. channels.Select(c => new ChannelExport(
                c.Id,
                NotificationChannel.TypeName(c.Type),
                c.Name,
                c.Enabled,
                c.IsDefault,
                c.Settings.Recipients,
                c.Settings.ChatId,
                c.UrlHost,
                includeSecrets && c.ProtectedSecrets is { } secrets ? ChannelSecrets(secrets) : null))],
            Rules = [.. rules.Select(r => new RuleExport(r.Id, RuleInput(r)))],
            MessageTemplates = [.. messages
                .Select(m => new MessageTemplateExport(NotificationEvents.Name(m.Event), m.Locale, MessageTemplate.KindName(m.Kind), new MessageTemplateInput(m.Subject, m.Html, m.Text)))
                .OrderBy(m => m.Event, StringComparer.Ordinal).ThenBy(m => m.Locale, StringComparer.Ordinal).ThenBy(m => m.Kind, StringComparer.Ordinal)],
            NotificationSettings = notificationSettings is null
                ? null
                : new NotificationSettingsInput(
                    Domain.Notifications.NotificationSettings.DayName(notificationSettings.ReportDay),
                    notificationSettings.ReportHour,
                    notificationSettings.ReportTimeZone,
                    notificationSettings.AnomalyFactor),
            Email = email is null
                ? null
                : new EmailExport(
                    email.Host,
                    email.Port,
                    SecurityName(email.Security),
                    email.Username,
                    email.FromAddress,
                    email.FromName,
                    email.PasswordProtected is not null,
                    includeSecrets && email.PasswordProtected is { } smtpPassword ? protector.Unprotect(EmailConnection.PasswordPurpose, smtpPassword) : null),
            AlertThresholds = thresholds is null ? null : new AlertThresholdsExport(thresholds.QuotaWarningPercent, thresholds.LateFactor),
        };
    }

    public static string KindName(AgentLabelKind kind) => kind == AgentLabelKind.Group ? "group" : "tag";

    public static string SecurityName(SmtpSecurity security) => security switch
    {
        SmtpSecurity.None => "none",
        SmtpSecurity.SslOnConnect => "sslOnConnect",
        _ => "startTls",
    };

    /// <summary>A job as the API would receive it to create it again, alerts included.</summary>
    public static JobInput JobInput(BackupJob job, Application.Alerts.JobAlertsDto alerts)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(alerts);
        var bandwidth = job.Bandwidth;
        return new JobInput(
            job.Name,
            job.Enabled,
            [.. job.Sources.Select(SourceInput)],
            [.. job.Excludes],
            bandwidth is null
                ? null
                : new BandwidthLimitInput(
                    bandwidth.DefaultKiBPerSecond,
                    bandwidth.TimeZone,
                    [.. bandwidth.Windows.Select(w => new BandwidthWindowInput(
                        w.Start.ToString("HH:mm", CultureInfo.InvariantCulture),
                        w.End.ToString("HH:mm", CultureInfo.InvariantCulture),
                        [.. BandwidthLimit.DayNames(w.Days)],
                        w.KiBPerSecond))]),
            job.Cron is null ? null : new JobScheduleInput(job.Cron, job.TimeZone, job.CatchUp),
            new RetentionInput(job.KeepLast, job.KeepDaily, job.KeepWeekly, job.KeepMonthly, job.KeepYearly, RetentionPolicy.ModeName(job.PruneMode)),
            new JobHooksInput(job.PreHook, job.PostHook, job.ContinueOnPreHookFailure),
            new JobAlertsInput(alerts.OnFailure, alerts.OnSuccess, alerts.OnLate, [.. alerts.Recipients], alerts.LateAfterHours),
            job.ConsistencyProject is null ? null : new DockerConsistencyInput(job.ConsistencyProject, job.ConsistencyMaxStopSeconds));
    }

    public static DatabaseInstanceInput InstanceInput(DatabaseInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return new DatabaseInstanceInput(
            instance.Name,
            DatabaseNames.EngineName(instance.Engine),
            DatabaseNames.ModeName(instance.Mode),
            instance.ContainerId,
            instance.ComposeProject,
            instance.Host,
            instance.Port,
            instance.Username,
            instance.CredentialsFromContainer,
            FilePath: instance.FilePath);
    }

    public static NotificationRuleInput RuleInput(NotificationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new NotificationRuleInput(
            rule.Name,
            NotificationEvents.Name(rule.Event),
            rule.ChannelId,
            rule.Enabled,
            new RuleFilterInput(rule.Filter.AgentIds, rule.Filter.GroupIds, rule.Filter.JobIds),
            [.. rule.Recipients],
            rule.Threshold,
            rule.CooldownMinutes,
            rule.GroupSeconds,
            rule.NotifyRecovery);
    }

    private static JobSourceInput SourceInput(JobSource source) => source switch
    {
        PathSource path => new JobSourceInput(JobSource.PathType, path.Path),
        DatabaseSource database => new JobSourceInput(JobSource.DatabaseType, null, database.InstanceId, [.. database.Databases]),
        ComposeProjectSource compose => new JobSourceInput(JobSource.ComposeType, null, Project: compose.Project, IncludeEnvFiles: compose.IncludeEnvFiles),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source.Type, "Unknown source type."),
    };

    private DestinationSecretsExport DestinationSecrets(string encrypted)
    {
        var config = DestinationConfigCodec.Unprotect(protector, encrypted);
        return new DestinationSecretsExport(config.ClientId, config.ClientSecret, config.Scope, config.TokenJson);
    }

    private ChannelSecretsExport ChannelSecrets(string encrypted)
    {
        var secrets = JsonSerializer.Deserialize<ChannelSecrets>(protector.Unprotect(ChannelSender.SecretsPurpose, encrypted), JsonSerializerOptions.Web)
            ?? Domain.Notifications.ChannelSecrets.Empty;
        return new ChannelSecretsExport(secrets.Url, secrets.Token);
    }
}
