using BackupHub.Application.Notifications;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// The notification engine of the tenant in scope (phase 08). For each occurrence: the enabled rules of the event whose
/// channel is enabled and whose filter takes the agent and the job; for each such rule, the occurrence is dropped if the
/// rule already notified it (idempotence), if the condition it reports is already reported, or if an identical
/// notification left less than the rule's minimal delay ago; otherwise it is queued, joined to the burst the rule is
/// gathering if it groups. A failure, a lateness or an offline agent stays open until its recovery, told by the same rule.
/// </summary>
internal sealed class NotificationEngine(BackupHubDbContext db, TimeProvider timeProvider) : INotificationEvents
{
    /// <summary>The events reported once while their condition lasts.</summary>
    private static bool IsCondition(NotificationEvent value) => value is NotificationEvent.JobLate
        or NotificationEvent.AgentOffline
        or NotificationEvent.CertificateExpiring
        or NotificationEvent.QuotaNearlyFull;

    public Task<int> PublishAsync(NotificationOccurrence occurrence, CancellationToken cancellationToken) =>
        PublishAsync(occurrence, null, cancellationToken);

    /// <param name="replacedOnChannels">Channels that already received the recovery of this very run: a success is not
    /// sent there as well (the recovery replaces it, as in 05c).</param>
    public async Task<int> PublishAsync(NotificationOccurrence occurrence, IReadOnlySet<Guid>? replacedOnChannels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        try
        {
            var rules = await db.NotificationRules.Where(r => r.Enabled && r.Event == occurrence.Event).ToListAsync(cancellationToken);
            if (rules.Count == 0)
            {
                return 0;
            }

            var channels = await ChannelsAsync(rules, cancellationToken);
            var groups = occurrence.AgentId is { } agentId ? await GroupsOfAsync(agentId, cancellationToken) : [];
            var model = occurrence.Model with { Error = NotificationText.Clean(occurrence.Model.Error) };
            var now = timeProvider.GetUtcNow();
            var count = 0;
            foreach (var rule in rules)
            {
                if (!channels.TryGetValue(rule.ChannelId, out var channel) || !rule.Matches(occurrence.AgentId, occurrence.JobId, groups))
                {
                    continue;
                }

                if (replacedOnChannels?.Contains(channel.Id) == true)
                {
                    // Remembered all the same, so that a replayed success does not come out afterwards.
                    if (!await EmittedAsync(rule.Id, occurrence.EventKey, cancellationToken))
                    {
                        db.NotificationEmissions.Add(NotificationEmission.Create(Guid.CreateVersion7(now), rule.Id, occurrence.Event, occurrence.SubjectKey, occurrence.EventKey, now));
                    }

                    continue;
                }

                if (await QueueAsync(rule, channel, occurrence.Event, occurrence.SubjectKey, occurrence.EventKey, model, now, cancellationToken))
                {
                    count++;
                }
            }

            await SaveAsync(cancellationToken);
            return count;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Ends the conditions of <paramref name="subjectKey"/> opened by <paramref name="opened"/>: each rule that reported
    /// one and asks for it tells the end (<paramref name="recovery"/>), once, whatever the number of conditions it ends.
    /// </summary>
    /// <returns>The channels that received a recovery.</returns>
    public async Task<IReadOnlySet<Guid>> ResolveAsync(
        string subjectKey,
        IReadOnlyCollection<NotificationEvent> opened,
        NotificationEvent recovery,
        NotificationModel model,
        string eventKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        var notified = new HashSet<Guid>();
        try
        {
            var conditions = await db.NotificationConditions
                .Where(c => c.SubjectKey == subjectKey && opened.Contains(c.Event))
                .ToListAsync(cancellationToken);
            if (conditions.Count == 0)
            {
                return notified;
            }

            db.NotificationConditions.RemoveRange(conditions);
            await RecoverAsync(conditions, recovery, model, eventKey, notified, cancellationToken);
            await SaveAsync(cancellationToken);
            return notified;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// The conditions watched by the sweeps (offline agents, certificates, full accounts): for each enabled rule of those
    /// events, the conditions that start are reported, those that end are closed (an agent back online is told when the
    /// rule asks for it).
    /// </summary>
    /// <param name="current">For each event, the subjects whose condition holds now, with their agent and model.</param>
    /// <returns>The number of notifications queued.</returns>
    public async Task<int> SweepAsync(IReadOnlyDictionary<NotificationEvent, IReadOnlyList<SweptSubject>> current, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        try
        {
            var events = current.Keys.ToList();
            var rules = await db.NotificationRules.Where(r => events.Contains(r.Event)).ToListAsync(cancellationToken);
            var conditions = await db.NotificationConditions.Where(c => events.Contains(c.Event)).ToListAsync(cancellationToken);
            var channels = await ChannelsAsync(rules, cancellationToken);
            var agentIds = current.Values.SelectMany(s => s).Select(s => s.AgentId).OfType<Guid>().Distinct().ToList();
            var groups = (await db.AgentLabelAssignments.AsNoTracking()
                    .Where(a => agentIds.Contains(a.AgentId))
                    .Join(db.AgentLabels.Where(l => l.Kind == AgentLabelKind.Group), a => a.LabelId, l => l.Id, (a, l) => new { a.AgentId, l.Id })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.AgentId)
                .ToDictionary(g => g.Key, g => (IReadOnlyCollection<Guid>)[.. g.Select(x => x.Id)]);
            var now = timeProvider.GetUtcNow();
            var queued = 0;
            foreach (var rule in rules)
            {
                var own = conditions.Where(c => c.RuleId == rule.Id).ToList();
                if (!rule.Enabled || !channels.TryGetValue(rule.ChannelId, out var channel))
                {
                    // A rule switched off forgets what it reported: switched on again, it reports anew.
                    db.NotificationConditions.RemoveRange(own);
                    continue;
                }

                var holding = current[rule.Event]
                    .Where(s => rule.Matches(s.AgentId, null, s.AgentId is { } id ? groups.GetValueOrDefault(id) ?? [] : []) && s.Holds(rule))
                    .ToDictionary(s => s.SubjectKey, StringComparer.Ordinal);
                foreach (var ended in own.Where(c => !holding.ContainsKey(c.SubjectKey)))
                {
                    db.NotificationConditions.Remove(ended);
                    if (ended.Event == NotificationEvent.AgentOffline && rule.NotifyRecovery && Back(current, ended.SubjectKey) is { } back)
                    {
                        var key = $"online:{ended.SubjectKey}:{ended.OpenedAt.UtcTicks}";
                        if (!await EmittedAsync(rule.Id, key, cancellationToken))
                        {
                            db.NotificationEmissions.Add(NotificationEmission.Create(Guid.CreateVersion7(now), rule.Id, NotificationEvent.AgentOnline, ended.SubjectKey, key, now));
                            if (Enqueue(rule, channel, NotificationEvent.AgentOnline, back, now))
                            {
                                queued++;
                            }
                        }
                    }
                }

                foreach (var subject in holding.Values.Where(s => own.All(c => c.SubjectKey != s.SubjectKey)))
                {
                    var key = $"{NotificationEvents.Name(rule.Event)}:{subject.SubjectKey}:{now.UtcTicks}";
                    if (await QueueAsync(rule, channel, rule.Event, subject.SubjectKey, key, subject.ModelFor(rule), now, cancellationToken))
                    {
                        queued++;
                    }
                }
            }

            await SaveAsync(cancellationToken);
            return queued;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>The model of an agent seen again: the sweeps pass every active agent under <see cref="SweptSubject.Back"/>.</summary>
    private static NotificationModel? Back(IReadOnlyDictionary<NotificationEvent, IReadOnlyList<SweptSubject>> current, string subjectKey) =>
        current.TryGetValue(NotificationEvent.AgentOnline, out var online) ? online.FirstOrDefault(s => s.SubjectKey == subjectKey)?.Model : null;

    private async Task<bool> QueueAsync(
        NotificationRule rule,
        NotificationChannel channel,
        NotificationEvent notificationEvent,
        string subjectKey,
        string eventKey,
        NotificationModel model,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (channel.Type == ChannelType.Email && Recipients(rule, channel).Count == 0)
        {
            // Nobody to write to: nothing is sent (F36).
            return false;
        }

        if (await EmittedAsync(rule.Id, eventKey, cancellationToken))
        {
            return false;
        }

        var opensCondition = IsCondition(notificationEvent) || (rule.NotifyRecovery && NotificationEvents.HasRecovery(notificationEvent));
        var open = opensCondition && await db.NotificationConditions.AnyAsync(
            c => c.RuleId == rule.Id && c.Event == notificationEvent && c.SubjectKey == subjectKey, cancellationToken);
        if (open && IsCondition(notificationEvent))
        {
            return false;
        }

        if (rule.CooldownMinutes > 0)
        {
            var since = now.AddMinutes(-rule.CooldownMinutes);
            if (await db.NotificationEmissions.AnyAsync(
                    e => e.RuleId == rule.Id && e.Event == notificationEvent && e.SubjectKey == subjectKey && e.CreatedAt > since, cancellationToken))
            {
                return false;
            }
        }

        db.NotificationEmissions.Add(NotificationEmission.Create(Guid.CreateVersion7(now), rule.Id, notificationEvent, subjectKey, eventKey, now));
        if (opensCondition && !open)
        {
            db.NotificationConditions.Add(NotificationCondition.Open(Guid.CreateVersion7(now), rule.Id, notificationEvent, subjectKey, now));
        }

        return await JoinOrEnqueueAsync(rule, channel, notificationEvent, model, now, cancellationToken);
    }

    private async Task RecoverAsync(
        IReadOnlyList<NotificationCondition> conditions,
        NotificationEvent recovery,
        NotificationModel model,
        string eventKey,
        HashSet<Guid> notified,
        CancellationToken cancellationToken)
    {
        var ruleIds = conditions.Select(c => c.RuleId).Distinct().ToList();
        var rules = await db.NotificationRules.Where(r => ruleIds.Contains(r.Id) && r.Enabled && r.NotifyRecovery).ToListAsync(cancellationToken);
        var channels = await ChannelsAsync(rules, cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var rule in rules)
        {
            if (!channels.TryGetValue(rule.ChannelId, out var channel) || await EmittedAsync(rule.Id, eventKey, cancellationToken))
            {
                continue;
            }

            // A failure ended by a success is a recovery after a failure, even if the job was late as well.
            var from = conditions.Where(c => c.RuleId == rule.Id).Select(c => c.Event).OrderBy(e => e == NotificationEvent.RunFailed ? 0 : 1).First();
            var subject = conditions.First(c => c.RuleId == rule.Id).SubjectKey;
            db.NotificationEmissions.Add(NotificationEmission.Create(Guid.CreateVersion7(now), rule.Id, recovery, subject, eventKey, now));
            if (await JoinOrEnqueueAsync(rule, channel, recovery, model with { RecoveredFrom = from }, now, cancellationToken))
            {
                notified.Add(channel.Id);
            }
        }
    }

    private async Task<bool> JoinOrEnqueueAsync(NotificationRule rule, NotificationChannel channel, NotificationEvent notificationEvent, NotificationModel model, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (rule.GroupSeconds > 0)
        {
            var gathering = db.NotificationDeliveries.Local.FirstOrDefault(d => d.RuleId == rule.Id && d.Event == notificationEvent && d.TryJoin(model, now));
            if (gathering is not null)
            {
                return true;
            }

            var open = await db.NotificationDeliveries
                .Where(d => d.RuleId == rule.Id && d.Event == notificationEvent && d.Status == DeliveryStatus.Pending && d.Attempts == 0 && d.GroupUntil > now)
                .OrderBy(d => d.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (open is not null && open.TryJoin(model, now))
            {
                return true;
            }
        }

        return Enqueue(rule, channel, notificationEvent, model, now);
    }

    private bool Enqueue(NotificationRule rule, NotificationChannel channel, NotificationEvent notificationEvent, NotificationModel model, DateTimeOffset now)
    {
        var recipients = channel.Type == ChannelType.Email ? Recipients(rule, channel) : [];
        if (channel.Type == ChannelType.Email && recipients.Count == 0)
        {
            return false;
        }

        db.NotificationDeliveries.Add(NotificationDelivery.Queue(Guid.CreateVersion7(now), channel, rule.Id, notificationEvent, model, recipients, rule.GroupSeconds, now));
        return true;
    }

    private static IReadOnlyList<string> Recipients(NotificationRule rule, NotificationChannel channel) =>
        rule.Recipients.Count > 0 ? rule.Recipients : channel.Settings.Recipients;

    private Task<bool> EmittedAsync(Guid ruleId, string eventKey, CancellationToken cancellationToken) =>
        db.NotificationEmissions.Local.Any(e => e.RuleId == ruleId && e.EventKey == eventKey)
            ? Task.FromResult(true)
            : db.NotificationEmissions.AnyAsync(e => e.RuleId == ruleId && e.EventKey == eventKey, cancellationToken);

    private async Task<Dictionary<Guid, NotificationChannel>> ChannelsAsync(IReadOnlyList<NotificationRule> rules, CancellationToken cancellationToken)
    {
        var ids = rules.Select(r => r.ChannelId).Distinct().ToList();
        return await db.NotificationChannels.AsNoTracking().Where(c => ids.Contains(c.Id) && c.Enabled).ToDictionaryAsync(c => c.Id, cancellationToken);
    }

    private async Task<IReadOnlyCollection<Guid>> GroupsOfAsync(Guid agentId, CancellationToken cancellationToken) =>
        await db.AgentLabelAssignments.AsNoTracking()
            .Where(a => a.AgentId == agentId)
            .Join(db.AgentLabels.Where(l => l.Kind == AgentLabelKind.Group), a => a.LabelId, l => l.Id, (a, l) => l.Id)
            .ToListAsync(cancellationToken);

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The same occurrence was notified meanwhile (unique key of the emissions): once is enough.
        }
    }
}

/// <summary>A subject whose condition holds at the time of a sweep.</summary>
/// <param name="Holds">Whether it holds for a rule (its threshold): an agent offline for 20 minutes holds for a rule
/// of 15 minutes, not for one of 30.</param>
/// <param name="ModelFor">The model told by a rule (its threshold appears in it).</param>
internal sealed record SweptSubject(
    string SubjectKey,
    Guid? AgentId,
    NotificationModel Model,
    Func<NotificationRule, bool> Holds,
    Func<NotificationRule, NotificationModel> ModelFor);

internal static class JobRunModels
{
    public static NotificationModel Of(JobRun run, string? jobName, string? agentName) => new()
    {
        JobName = jobName,
        AgentName = agentName,
        JobId = run.JobId,
        AgentId = run.AgentId,
        RunId = run.Id,
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt,
        DurationMs = run.DurationMs ?? (run.FinishedAt is { } end ? (long)(end - run.StartedAt).TotalMilliseconds : null),
        DataAddedBytes = run.DataAddedBytes,
        TotalBytesProcessed = run.TotalBytesProcessed,
        Error = run.ErrorMessage,
    };
}
