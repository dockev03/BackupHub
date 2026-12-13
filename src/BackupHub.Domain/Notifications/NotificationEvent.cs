namespace BackupHub.Domain.Notifications;

/// <summary>
/// What a notification is about (phase 08). A rule subscribes to one of the events up to
/// <see cref="DeletionRequested"/>; <see cref="Recovered"/>, <see cref="AgentOnline"/> and <see cref="Test"/> are only
/// sent: the first two by the rule whose alert they end, the last by the « Send a test » button.
/// </summary>
public enum NotificationEvent
{
    RunFailed,
    RunSucceeded,

    /// <summary>A scheduled job has had no success for too long.</summary>
    JobLate,

    /// <summary>An active agent has not been seen for the rule's threshold (minutes).</summary>
    AgentOffline,

    /// <summary>The current certificate of an agent expires within the rule's threshold (days) and was not renewed.</summary>
    CertificateExpiring,

    /// <summary>The account of a destination is fuller than the rule's threshold (percent) or the tenant's.</summary>
    QuotaNearlyFull,

    /// <summary>An integrity check found damage, or could not run.</summary>
    IntegrityFailed,

    /// <summary>A restore test found a difference, or could not run.</summary>
    RestoreTestFailed,

    /// <summary>Someone asked to delete snapshots (F26): sent at once, during the grace period.</summary>
    DeletionRequested,

    /// <summary>A successful backup far from the habit of its job (F35): volume added or duration.</summary>
    Anomaly,

    /// <summary>The weekly report of the tenant (F33), at the day and hour of its settings.</summary>
    WeeklyReport,

    /// <summary>The first success of a job after a failure or a lateness that the rule reported.</summary>
    Recovered,

    /// <summary>An agent reported offline by the rule is seen again.</summary>
    AgentOnline,

    Test,
}

public static class NotificationEvents
{
    /// <summary>The events a rule may subscribe to.</summary>
    public static IReadOnlyList<NotificationEvent> Subscribable { get; } =
    [
        NotificationEvent.RunFailed,
        NotificationEvent.RunSucceeded,
        NotificationEvent.JobLate,
        NotificationEvent.AgentOffline,
        NotificationEvent.CertificateExpiring,
        NotificationEvent.QuotaNearlyFull,
        NotificationEvent.IntegrityFailed,
        NotificationEvent.RestoreTestFailed,
        NotificationEvent.DeletionRequested,
        NotificationEvent.Anomaly,
        NotificationEvent.WeeklyReport,
    ];

    public static bool IsSubscribable(NotificationEvent value) => Subscribable.Contains(value);

    /// <summary>The events whose alert stays open until a recovery (<see cref="NotificationRule.NotifyRecovery"/>).</summary>
    public static bool HasRecovery(NotificationEvent value) =>
        value is NotificationEvent.RunFailed or NotificationEvent.JobLate or NotificationEvent.AgentOffline;

    /// <summary>The name of the API and the templates: camelCase of the member.</summary>
    public static string Name(NotificationEvent value) => value switch
    {
        NotificationEvent.RunFailed => "runFailed",
        NotificationEvent.RunSucceeded => "runSucceeded",
        NotificationEvent.JobLate => "jobLate",
        NotificationEvent.AgentOffline => "agentOffline",
        NotificationEvent.CertificateExpiring => "certificateExpiring",
        NotificationEvent.QuotaNearlyFull => "quotaNearlyFull",
        NotificationEvent.IntegrityFailed => "integrityFailed",
        NotificationEvent.RestoreTestFailed => "restoreTestFailed",
        NotificationEvent.DeletionRequested => "deletionRequested",
        NotificationEvent.Anomaly => "anomaly",
        NotificationEvent.WeeklyReport => "weeklyReport",
        NotificationEvent.Recovered => "recovered",
        NotificationEvent.AgentOnline => "agentOnline",
        _ => "test",
    };

    public static bool TryParse(string? name, out NotificationEvent value)
    {
        foreach (var candidate in Enum.GetValues<NotificationEvent>())
        {
            if (string.Equals(Name(candidate), name, StringComparison.Ordinal))
            {
                value = candidate;
                return true;
            }
        }

        value = default;
        return false;
    }
}
