using System.Net.Mail;

namespace BackupHub.Domain.Alerts;

/// <summary>The e-mail alerts of a job as received from the API; absent fields take the defaults.</summary>
/// <param name="LateAfterHours">Hours without success before the job is late; absent: a multiple of its period.</param>
public sealed record JobAlertsInput(
    bool? OnFailure,
    bool? OnSuccess,
    bool? OnLate,
    IReadOnlyList<string?>? Recipients,
    int? LateAfterHours);

/// <summary>
/// The e-mail alerts of a job (F36): on failure (default on), on success (default off), when late (default on) and
/// the people who receive them. Nobody to write to means nothing is sent.
/// </summary>
public sealed record JobAlerts
{
    public const int MaxRecipients = 10;
    public const int AddressMaxLength = 254;
    public const int LateAfterMaxHours = 24 * 365;

    /// <summary>A job is late after this many of its own periods without success, by default.</summary>
    public const int DefaultLateFactor = 2;

    public static readonly JobAlerts Default = new(true, false, true, [], null);

    private JobAlerts(bool onFailure, bool onSuccess, bool onLate, IReadOnlyList<string> recipients, int? lateAfterHours)
    {
        OnFailure = onFailure;
        OnSuccess = onSuccess;
        OnLate = onLate;
        Recipients = recipients;
        LateAfterHours = lateAfterHours;
    }

    public bool OnFailure { get; }

    public bool OnSuccess { get; }

    public bool OnLate { get; }

    public IReadOnlyList<string> Recipients { get; }

    /// <summary>Null: <see cref="DefaultLateFactor"/> times the period of the job's schedule.</summary>
    public int? LateAfterHours { get; }

    public static JobAlerts Restore(bool onFailure, bool onSuccess, bool onLate, IReadOnlyList<string> recipients, int? lateAfterHours) =>
        new(onFailure, onSuccess, onLate, recipients, lateAfterHours);

    /// <param name="alerts"><see cref="Default"/> when the input is absent.</param>
    /// <param name="errors">Field (<c>alerts.recipients</c>, <c>alerts.lateAfterHours</c>) to messages, empty when valid.</param>
    public static bool TryCreate(JobAlertsInput? input, out JobAlerts alerts, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        alerts = Default;
        if (input is null)
        {
            return true;
        }

        var recipients = new List<string>();
        foreach (var raw in input.Recipients ?? [])
        {
            var address = raw?.Trim() ?? string.Empty;
            if (!IsAddress(address))
            {
                errors["alerts.recipients"] = [$"'{Shorten(address)}' is not an e-mail address."];
                break;
            }

            if (!recipients.Contains(address, StringComparer.OrdinalIgnoreCase))
            {
                recipients.Add(address);
            }
        }

        if (recipients.Count > MaxRecipients)
        {
            errors["alerts.recipients"] = [$"At most {MaxRecipients} recipients."];
        }

        if (input.LateAfterHours is < 1 or > LateAfterMaxHours)
        {
            errors["alerts.lateAfterHours"] = [$"Between 1 and {LateAfterMaxHours} hours."];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        alerts = new JobAlerts(
            input.OnFailure ?? Default.OnFailure,
            input.OnSuccess ?? Default.OnSuccess,
            input.OnLate ?? Default.OnLate,
            recipients,
            input.LateAfterHours);
        return true;
    }

    /// <summary>A plain address (<c>name@host</c>), without display name, comment or control character.</summary>
    public static bool IsAddress(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= AddressMaxLength
        && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '"' or ',' or ';' or '(' or ')')
        && MailAddress.TryCreate(value, out var parsed)
        && string.Equals(parsed.Address, value, StringComparison.Ordinal)
        && (parsed.Host.Contains('.', StringComparison.Ordinal) || parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>How long without a success makes the job late: its override, or <paramref name="factor"/> periods.</summary>
    public TimeSpan LateAfter(TimeSpan period, int factor) =>
        LateAfterHours is { } hours ? TimeSpan.FromHours(hours) : period * factor;

    private static string Shorten(string value) => value.Length <= 40 ? value : value[..40] + "...";
}
