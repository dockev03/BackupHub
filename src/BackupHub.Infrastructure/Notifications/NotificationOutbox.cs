using BackupHub.Application.Notifications;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// Sends the due notifications of the tenant in scope, one by one, saving after each so that a crash never sends one
/// twice. A failure is tried again after the next delay of <see cref="AlertsOptions.RetryDelays"/>; a refusal that cannot
/// change, or the last attempt, gives the message up with its error, visible in the send log. The burst a rule gathers
/// goes out when its grouping delay is over.
/// </summary>
internal sealed partial class NotificationOutbox(
    BackupHubDbContext db,
    ChannelSender sender,
    IOptions<AlertsOptions> options,
    ILogger<NotificationOutbox> logger) : INotificationOutbox
{
    public async Task<int> DispatchAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        try
        {
            var due = await db.NotificationDeliveries
                .Where(d => d.Status == DeliveryStatus.Pending && d.NextAttemptAt <= now)
                .OrderBy(d => d.NextAttemptAt).ThenBy(d => d.Id)
                .Take(settings.BatchSize)
                .ToListAsync(cancellationToken);
            await ForgetOldAsync(now, settings, cancellationToken);
            if (due.Count == 0)
            {
                return 0;
            }

            var channelIds = due.Select(d => d.ChannelId).OfType<Guid>().Distinct().ToList();
            var channels = await db.NotificationChannels.AsNoTracking().Where(c => channelIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
            var sent = 0;
            foreach (var delivery in due)
            {
                if (delivery.ChannelId is not { } channelId || !channels.TryGetValue(channelId, out var channel))
                {
                    delivery.Abandon("channel_deleted");
                }
                else if (!channel.Enabled)
                {
                    delivery.Abandon("channel_disabled");
                }
                else if (await TrySendAsync(delivery, channel, now, settings, cancellationToken))
                {
                    sent++;
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            return sent;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task<bool> TrySendAsync(NotificationDelivery delivery, NotificationChannel channel, DateTimeOffset now, AlertsOptions settings, CancellationToken cancellationToken)
    {
        try
        {
            await sender.SendAsync(channel, delivery.Event, delivery.Items, delivery.Recipients, null, cancellationToken);
            delivery.MarkSent(now);
            return true;
        }
        catch (NotificationSendException exception)
        {
            var attemptsAfter = delivery.Attempts + 1;
            var retry = !exception.Permanent && attemptsAfter <= settings.Delays.Count;
            delivery.MarkAttemptFailed(exception.Code, retry ? now + settings.Delays[attemptsAfter - 1] : null);
            LogFailed(logger, delivery.Id, delivery.Event, delivery.ChannelType, attemptsAfter, retry);
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A message that cannot even be written (template, data) will not be better next time.
            delivery.MarkAttemptFailed("render_failed", null);
            LogRenderFailed(logger, delivery.Id, delivery.Event, exception.GetType().Name);
            return false;
        }
    }

    private async Task ForgetOldAsync(DateTimeOffset now, AlertsOptions settings, CancellationToken cancellationToken)
    {
        var cutoff = now - settings.HistoryRetention;
        await db.NotificationDeliveries.Where(d => d.Status != DeliveryStatus.Pending && d.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
        await db.NotificationEmissions.Where(e => e.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    // The reason is shown in the send log, not here: an SMTP refusal may quote an address.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification {DeliveryId} ({Event}, {ChannelType}) not sent, attempt {Attempt}; will retry: {WillRetry}")]
    private static partial void LogFailed(ILogger logger, Guid deliveryId, NotificationEvent @event, ChannelType channelType, int attempt, bool willRetry);

    [LoggerMessage(Level = LogLevel.Error, Message = "Notification {DeliveryId} ({Event}) could not be written: {ExceptionType}")]
    private static partial void LogRenderFailed(ILogger logger, Guid deliveryId, NotificationEvent @event, string exceptionType);
}
