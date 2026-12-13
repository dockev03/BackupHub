using System.Security.Cryptography;
using BackupHub.Application.Audit;
using BackupHub.Application.Notifications;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// Channels, rules and send log of the tenant in scope (phase 08). The secrets of a channel are encrypted for the tenant
/// (S12) and never read back; the audit log names the channel and its type, never its URL nor its token.
/// </summary>
internal sealed class EfNotificationAdmin(
    BackupHubDbContext db,
    ChannelSender sender,
    IAuditLog audit,
    TimeProvider timeProvider) : INotificationAdmin
{
    public async Task<IReadOnlyList<NotificationChannelDto>> ListChannelsAsync(CancellationToken cancellationToken)
    {
        var channels = await db.NotificationChannels.AsNoTracking().OrderByDescending(c => c.IsDefault).ThenBy(c => c.Name).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var counts = await RuleCountsAsync(cancellationToken);
        return [.. channels.Select(c => ToDto(c, counts.GetValueOrDefault(c.Id)))];
    }

    public async Task<NotificationResult<NotificationChannelDto>> CreateChannelAsync(NotificationChannelInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!NotificationChannel.TryParseType(input.Type, out var type))
        {
            return Invalid<NotificationChannelDto>("type", "Expected one of: " + string.Join(", ", Enum.GetValues<ChannelType>().Select(NotificationChannel.TypeName)) + ".");
        }

        if (!NotificationChannel.TryValidate(type, input, null, out var name, out var settings, out var secrets, out var errors))
        {
            return new NotificationResult<NotificationChannelDto>(NotificationOutcome.Invalid, Errors: errors);
        }

        var now = timeProvider.GetUtcNow();
        var channel = NotificationChannel.Create(Guid.CreateVersion7(now), type, name, input.Enabled ?? true, settings, sender.ProtectSecrets(secrets), NotificationChannel.HostOf(secrets.Url), secrets.Token is not null, now);
        db.NotificationChannels.Add(channel);
        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(AuditAction.NotificationChannelCreated, userId, channel.Name, new() { ["channelId"] = channel.Id.ToString(), ["type"] = NotificationChannel.TypeName(type) });
        return new NotificationResult<NotificationChannelDto>(NotificationOutcome.Done, ToDto(channel, 0));
    }

    public async Task<NotificationResult<NotificationChannelDto>> UpdateChannelAsync(Guid channelId, NotificationChannelInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var channel = await db.NotificationChannels.SingleOrDefaultAsync(c => c.Id == channelId, cancellationToken);
        if (channel is null)
        {
            return new NotificationResult<NotificationChannelDto>(NotificationOutcome.NotFound);
        }

        if (input.Type is not null && input.Type != NotificationChannel.TypeName(channel.Type))
        {
            return Invalid<NotificationChannelDto>("type", "The type of a channel does not change.");
        }

        ChannelSecrets current;
        try
        {
            current = sender.ReadSecrets(channel);
        }
        catch (CryptographicException)
        {
            // The keys were lost: the secrets must be given again.
            current = ChannelSecrets.Empty;
        }

        if (!NotificationChannel.TryValidate(channel.Type, input, current, out var name, out var settings, out var secrets, out var errors))
        {
            return new NotificationResult<NotificationChannelDto>(NotificationOutcome.Invalid, Errors: errors);
        }

        var secretsChanged = secrets != current;
        channel.Update(
            name,
            channel.IsDefault || (input.Enabled ?? channel.Enabled),
            settings,
            secretsChanged ? sender.ProtectSecrets(secrets) : channel.ProtectedSecrets,
            NotificationChannel.HostOf(secrets.Url),
            secrets.Token is not null,
            timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(
            AuditAction.NotificationChannelUpdated,
            userId,
            channel.Name,
            new() { ["channelId"] = channel.Id.ToString(), ["type"] = NotificationChannel.TypeName(channel.Type), ["secretsChanged"] = secretsChanged ? "true" : "false" });
        var counts = await RuleCountsAsync(cancellationToken);
        return new NotificationResult<NotificationChannelDto>(NotificationOutcome.Done, ToDto(channel, counts.GetValueOrDefault(channel.Id)));
    }

    public async Task<NotificationResult<bool>> DeleteChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        var channel = await db.NotificationChannels.SingleOrDefaultAsync(c => c.Id == channelId, cancellationToken);
        if (channel is null)
        {
            return new NotificationResult<bool>(NotificationOutcome.NotFound);
        }

        if (channel.IsDefault)
        {
            return new NotificationResult<bool>(NotificationOutcome.Conflict, Code: "channel_default");
        }

        if (await db.NotificationRules.AnyAsync(r => r.ChannelId == channelId, cancellationToken))
        {
            return new NotificationResult<bool>(NotificationOutcome.Conflict, Code: "channel_in_use");
        }

        db.NotificationChannels.Remove(channel);
        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(AuditAction.NotificationChannelDeleted, userId, channel.Name, new() { ["channelId"] = channel.Id.ToString(), ["type"] = NotificationChannel.TypeName(channel.Type) });
        return new NotificationResult<bool>(NotificationOutcome.Done, true);
    }

    public async Task<NotificationResult<ChannelTestResult>> TestChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        var channel = await db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == channelId, cancellationToken);
        if (channel is null)
        {
            return new NotificationResult<ChannelTestResult>(NotificationOutcome.NotFound);
        }

        ChannelTestResult result;
        try
        {
            await sender.SendAsync(channel, NotificationEvent.Test, [new NotificationModel()], channel.Settings.Recipients, channel.Name, cancellationToken);
            result = new ChannelTestResult(true, null, null);
        }
        catch (NotificationSendException exception)
        {
            result = new ChannelTestResult(false, exception.Code == "no_recipient" || exception.Code == "smtp_not_configured" || exception.Code == "private_network_blocked" ? exception.Code : "send_failed", exception.Code);
        }

        await AuditAsync(
            AuditAction.NotificationChannelTested,
            userId,
            channel.Name,
            new() { ["channelId"] = channel.Id.ToString(), ["type"] = NotificationChannel.TypeName(channel.Type), ["code"] = result.Error ?? "sent" },
            result.Sent);
        return new NotificationResult<ChannelTestResult>(NotificationOutcome.Done, result);
    }

    public async Task<IReadOnlyList<NotificationRuleDto>> ListRulesAsync(CancellationToken cancellationToken) =>
        [
            .. (await db.NotificationRules.AsNoTracking().OrderBy(r => r.OwnerJobId != null).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(cancellationToken))
                .Select(NotificationRuleDto.From),
        ];

    public async Task<NotificationResult<NotificationRuleDto>> CreateRuleAsync(NotificationRuleInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (rule, refusal) = await ValidateAsync(input, cancellationToken);
        if (refusal is not null)
        {
            return refusal;
        }

        var now = timeProvider.GetUtcNow();
        var created = NotificationRule.Create(Guid.CreateVersion7(now), rule!, null, now);
        db.NotificationRules.Add(created);
        await db.SaveChangesAsync(cancellationToken);
        await AuditRuleAsync(AuditAction.NotificationRuleCreated, userId, created);
        return new NotificationResult<NotificationRuleDto>(NotificationOutcome.Done, NotificationRuleDto.From(created));
    }

    public async Task<NotificationResult<NotificationRuleDto>> UpdateRuleAsync(Guid ruleId, NotificationRuleInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var existing = await db.NotificationRules.SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (existing is null)
        {
            return new NotificationResult<NotificationRuleDto>(NotificationOutcome.NotFound);
        }

        if (existing.OwnerJobId is not null)
        {
            return new NotificationResult<NotificationRuleDto>(NotificationOutcome.Conflict, Code: "rule_owned_by_job");
        }

        var (rule, refusal) = await ValidateAsync(input, cancellationToken);
        if (refusal is not null)
        {
            return refusal;
        }

        var changedFlow = existing.Event != rule!.Event || existing.ChannelId != rule.ChannelId || existing.Filter != rule.Filter;
        existing.Apply(rule, timeProvider.GetUtcNow());
        if (changedFlow || !rule.Enabled)
        {
            // What the rule reported no longer means the same: it starts again from nothing.
            await db.NotificationConditions.Where(c => c.RuleId == ruleId).ExecuteDeleteAsync(cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        await AuditRuleAsync(AuditAction.NotificationRuleUpdated, userId, existing);
        return new NotificationResult<NotificationRuleDto>(NotificationOutcome.Done, NotificationRuleDto.From(existing));
    }

    public async Task<NotificationResult<bool>> DeleteRuleAsync(Guid ruleId, Guid userId, CancellationToken cancellationToken)
    {
        var rule = await db.NotificationRules.SingleOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule is null)
        {
            return new NotificationResult<bool>(NotificationOutcome.NotFound);
        }

        if (rule.OwnerJobId is not null)
        {
            return new NotificationResult<bool>(NotificationOutcome.Conflict, Code: "rule_owned_by_job");
        }

        db.NotificationRules.Remove(rule);
        await db.SaveChangesAsync(cancellationToken);
        await AuditRuleAsync(AuditAction.NotificationRuleDeleted, userId, rule);
        return new NotificationResult<bool>(NotificationOutcome.Done, true);
    }

    public async Task<IReadOnlyList<NotificationDeliveryDto>> ListDeliveriesAsync(int limit, CancellationToken cancellationToken)
    {
        var deliveries = await db.NotificationDeliveries.AsNoTracking()
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(cancellationToken);
        return
        [
            .. deliveries.Select(d => new NotificationDeliveryDto(
                d.Id,
                d.ChannelId,
                NotificationChannel.TypeName(d.ChannelType),
                d.ChannelName,
                d.RuleId,
                NotificationEvents.Name(d.Event),
                [.. d.Items.Select(i => i.JobName ?? i.AgentName ?? i.DestinationName).OfType<string>().Distinct(StringComparer.Ordinal)],
                d.Recipients,
                EfEmailAdmin.StatusName(d.Status),
                d.Attempts,
                d.LastError,
                d.CreatedAt,
                d.SentAt,
                d.NextAttemptAt)),
        ];
    }

    private async Task<(ValidRule? Rule, NotificationResult<NotificationRuleDto>? Refusal)> ValidateAsync(NotificationRuleInput input, CancellationToken cancellationToken)
    {
        var channel = input.ChannelId is { } channelId
            ? await db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == channelId, cancellationToken)
            : null;
        if (!NotificationRule.TryValidate(input, channel?.Type ?? ChannelType.Webhook, out var rule, out var errors))
        {
            return (null, new NotificationResult<NotificationRuleDto>(NotificationOutcome.Invalid, Errors: errors));
        }

        if (channel is null)
        {
            errors["channelId"] = ["Unknown channel."];
        }

        var agents = rule.Filter.AgentIds.ToList();
        if (agents.Count > 0 && await db.Agents.CountAsync(a => agents.Contains(a.Id), cancellationToken) != agents.Count)
        {
            errors["filter.agentIds"] = ["Unknown agent."];
        }

        var groups = rule.Filter.GroupIds.ToList();
        if (groups.Count > 0 && await db.AgentLabels.CountAsync(l => groups.Contains(l.Id) && l.Kind == AgentLabelKind.Group, cancellationToken) != groups.Count)
        {
            errors["filter.groupIds"] = ["Unknown group."];
        }

        var jobs = rule.Filter.JobIds.ToList();
        if (jobs.Count > 0 && await db.BackupJobs.CountAsync(j => jobs.Contains(j.Id), cancellationToken) != jobs.Count)
        {
            errors["filter.jobIds"] = ["Unknown job."];
        }

        return errors.Count > 0
            ? (null, new NotificationResult<NotificationRuleDto>(NotificationOutcome.Invalid, Errors: errors))
            : (rule, null);
    }

    private async Task<Dictionary<Guid, int>> RuleCountsAsync(CancellationToken cancellationToken) =>
        await db.NotificationRules.AsNoTracking().GroupBy(r => r.ChannelId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

    private static NotificationChannelDto ToDto(NotificationChannel channel, int ruleCount) => new(
        channel.Id,
        NotificationChannel.TypeName(channel.Type),
        channel.Name,
        channel.Enabled,
        channel.IsDefault,
        channel.Settings.Recipients,
        channel.Settings.ChatId,
        channel.UrlHost is not null,
        channel.UrlHost,
        channel.HasToken,
        ruleCount,
        channel.CreatedAt,
        channel.UpdatedAt);

    private static NotificationResult<T> Invalid<T>(string field, string message) =>
        new(NotificationOutcome.Invalid, Errors: new Dictionary<string, string[]>(StringComparer.Ordinal) { [field] = [message] });

    private Task AuditRuleAsync(AuditAction action, Guid userId, NotificationRule rule) =>
        AuditAsync(action, userId, rule.Name.Length > 0 ? rule.Name : NotificationEvents.Name(rule.Event), new()
        {
            ["ruleId"] = rule.Id.ToString(),
            ["event"] = NotificationEvents.Name(rule.Event),
            ["channelId"] = rule.ChannelId.ToString(),
            ["enabled"] = rule.Enabled ? "true" : "false",
        });

    private Task AuditAsync(AuditAction action, Guid userId, string target, Dictionary<string, string> details, bool success = true) =>
        audit.WriteAsync(new AuditEvent(action, success) { UserId = userId, Target = target, Details = details }, CancellationToken.None);
}
