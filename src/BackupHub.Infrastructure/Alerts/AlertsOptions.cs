using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>Section <c>BackupHub:Alerts</c>: the e-mail queue and the late-job check (F36).</summary>
public sealed class AlertsOptions
{
    public const string SectionName = "BackupHub:Alerts";

    /// <summary>How often the send queue is read.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:30:00")]
    public TimeSpan DispatchInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the late jobs are looked for.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan LateCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Waits before each new attempt of a failed send; one more attempt than there are delays, then the mail is given
    /// up. Empty: <see cref="DefaultRetryDelays"/> (a configured list replaces it; an array default would be appended to).
    /// </summary>
    [MaxLength(10)]
    public TimeSpan[] RetryDelays { get; set; } = [];

    public static IReadOnlyList<TimeSpan> DefaultRetryDelays { get; } =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(6),
    ];

    /// <summary>The delays in force.</summary>
    public IReadOnlyList<TimeSpan> Delays => RetryDelays.Length > 0 ? RetryDelays : DefaultRetryDelays;

    /// <summary>Connection and answer time allowed to the SMTP server.</summary>
    [Range(typeof(TimeSpan), "00:00:02", "00:02:00")]
    public TimeSpan SmtpTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Sent and abandoned mails are forgotten after this long.</summary>
    [Range(typeof(TimeSpan), "1.00:00:00", "365.00:00:00")]
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Mails sent per pass and tenant.</summary>
    [Range(1, 200)]
    public int BatchSize { get; set; } = 20;

    /// <summary>Base address of the UI for the links of the mails (<c>BackupHub:PublicUrl</c>); no link without it.</summary>
    public Uri? PublicUrl { get; set; }
}
