namespace BackupHub.Domain.Notifications;

/// <summary>The settings as received from the API; an absent field takes the default.</summary>
/// <param name="ReportDay"><c>monday</c> to <c>sunday</c>.</param>
public sealed record NotificationSettingsInput(string? ReportDay, int? ReportHour, string? ReportTimeZone, int? AnomalyFactor);

/// <summary>
/// The notification settings of a tenant (phase 08): when the weekly report (F33) goes, and how far a backup must stray
/// from its habit to be an anomaly (F35). One row per tenant, created at the first change; absent, the defaults apply.
/// </summary>
public sealed class NotificationSettings
{
    public const DayOfWeek DefaultReportDay = DayOfWeek.Monday;
    public const int DefaultReportHour = 8;
    public const string DefaultReportTimeZone = "Europe/Paris";
    public const int TimeZoneMaxLength = 64;

    /// <summary>A report not sent within this delay after its time (the server was down) is skipped: it would only mislead.</summary>
    public static readonly TimeSpan ReportGrace = TimeSpan.FromHours(24);

    private NotificationSettings()
    {
    }

    public Guid TenantId { get; private init; }

    public DayOfWeek ReportDay { get; private set; } = DefaultReportDay;

    /// <summary>0 to 23, in <see cref="ReportTimeZone"/>.</summary>
    public int ReportHour { get; private set; } = DefaultReportHour;

    /// <summary>An IANA time zone.</summary>
    public string ReportTimeZone { get; private set; } = DefaultReportTimeZone;

    public int AnomalyFactor { get; private set; } = AnomalyDetector.DefaultFactor;

    /// <summary>The time of the last report sent (its slot), so that a slot gives one report.</summary>
    public DateTimeOffset? LastReportAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The settings of a tenant that never changed them.</summary>
    public static NotificationSettings Defaults(Guid tenantId) => new() { TenantId = tenantId };

    public static bool TryValidate(NotificationSettingsInput input, out ValidNotificationSettings? settings, out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(input);
        var found = new Dictionary<string, string[]>(StringComparer.Ordinal);
        errors = found;
        settings = null;
        var day = DefaultReportDay;
        if (input.ReportDay is { } dayName && !TryParseDay(dayName, out day))
        {
            found["reportDay"] = ["Expected monday to sunday."];
        }

        var hour = input.ReportHour ?? DefaultReportHour;
        if (hour is < 0 or > 23)
        {
            found["reportHour"] = ["Between 0 and 23."];
        }

        var zone = input.ReportTimeZone ?? DefaultReportTimeZone;
        if (zone.Length > TimeZoneMaxLength || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            found["reportTimeZone"] = ["Unknown time zone: expected an IANA name such as Europe/Paris."];
        }

        var factor = input.AnomalyFactor ?? AnomalyDetector.DefaultFactor;
        if (factor is < AnomalyDetector.MinFactor or > AnomalyDetector.MaxFactor)
        {
            found["anomalyFactor"] = [$"Between {AnomalyDetector.MinFactor} and {AnomalyDetector.MaxFactor}."];
        }

        if (found.Count > 0)
        {
            return false;
        }

        settings = new ValidNotificationSettings(day, hour, zone, factor);
        return true;
    }

    public void Apply(ValidNotificationSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ReportDay = settings.ReportDay;
        ReportHour = settings.ReportHour;
        ReportTimeZone = settings.ReportTimeZone;
        AnomalyFactor = settings.AnomalyFactor;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>
    /// The report due at <paramref name="now"/>: the latest report time at or before it, if within <see cref="ReportGrace"/>
    /// and not sent yet; null otherwise.
    /// </summary>
    public DateTimeOffset? DueReport(DateTimeOffset now)
    {
        var slot = LatestSlot(now);
        return now - slot < ReportGrace && (LastReportAt is null || LastReportAt < slot) ? slot : null;
    }

    /// <summary>Remembers that the report of <paramref name="slot"/> went (or was skipped).</summary>
    public void MarkReported(DateTimeOffset slot) => LastReportAt = slot.ToUniversalTime();

    /// <summary>The latest report time at or before <paramref name="now"/>, in UTC.</summary>
    public DateTimeOffset LatestSlot(DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(ReportTimeZone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var daysBack = ((int)local.DayOfWeek - (int)ReportDay + 7) % 7;
        var candidate = local.Date.AddDays(-daysBack).AddHours(ReportHour);
        if (candidate > local.DateTime)
        {
            candidate = candidate.AddDays(-7);
        }

        // A time skipped by a change to summer time is read one hour later.
        if (zone.IsInvalidTime(candidate))
        {
            candidate = candidate.AddHours(1);
        }

        return new DateTimeOffset(candidate, zone.GetUtcOffset(candidate)).ToUniversalTime();
    }

    public static string DayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "monday",
        DayOfWeek.Tuesday => "tuesday",
        DayOfWeek.Wednesday => "wednesday",
        DayOfWeek.Thursday => "thursday",
        DayOfWeek.Friday => "friday",
        DayOfWeek.Saturday => "saturday",
        _ => "sunday",
    };

    public static bool TryParseDay(string? name, out DayOfWeek day)
    {
        foreach (var candidate in Enum.GetValues<DayOfWeek>())
        {
            if (string.Equals(DayName(candidate), name, StringComparison.Ordinal))
            {
                day = candidate;
                return true;
            }
        }

        day = default;
        return false;
    }
}

/// <summary>Settings that passed <see cref="NotificationSettings.TryValidate"/>.</summary>
public sealed record ValidNotificationSettings(DayOfWeek ReportDay, int ReportHour, string ReportTimeZone, int AnomalyFactor);
