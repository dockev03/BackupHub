using BackupHub.Application.Jobs;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;

namespace BackupHub.Application.Configuration;

/// <summary>
/// What an encrypted configuration export carries (F45, schema 1), once decrypted. The settings reuse the API's input
/// records, so an import is validated by the same rules as a creation. Identifiers are those of the source instance:
/// the import matches them, then rewrites every reference to the target's own entities. Never in it: the CA, the user
/// accounts, the agents themselves (only <see cref="Agents"/>, the references used to match them), the history (runs,
/// audit, deliveries, restores) and the protection settings (S15). Secrets are present only with
/// <see cref="IncludesSecrets"/>.
/// </summary>
public sealed record ConfigurationPayload
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public DateTimeOffset ExportedAt { get; init; }

    public bool IncludesSecrets { get; init; }

    /// <summary>The instance's brand (global in v1, ADR-0014); null when nothing is customised.</summary>
    public BrandExport? Brand { get; init; }

    /// <summary>The agents the other entries reference: identifier, name and host name, to match them on the target.</summary>
    public IReadOnlyList<AgentReference> Agents { get; init; } = [];

    public IReadOnlyList<LabelExport> Labels { get; init; } = [];

    public IReadOnlyList<DestinationExport> Destinations { get; init; } = [];

    /// <summary>The restic repositories; their password only with secrets (decision D2 of 10a-2).</summary>
    public IReadOnlyList<RepositoryExport> Repositories { get; init; } = [];

    public IReadOnlyList<DatabaseInstanceExport> DatabaseInstances { get; init; } = [];

    public IReadOnlyList<JobExport> Jobs { get; init; } = [];

    /// <summary>The tenant's own templates; the built-in ones are part of the server.</summary>
    public IReadOnlyList<JobTemplateExport> JobTemplates { get; init; } = [];

    public IReadOnlyList<ChannelExport> Channels { get; init; } = [];

    /// <summary>The rules of the tenant; those owned by a job are part of the job (its <c>alerts</c>).</summary>
    public IReadOnlyList<RuleExport> Rules { get; init; } = [];

    /// <summary>The custom message templates; a missing one is the server's default.</summary>
    public IReadOnlyList<MessageTemplateExport> MessageTemplates { get; init; } = [];

    /// <summary>Null when the tenant keeps the defaults.</summary>
    public NotificationSettingsInput? NotificationSettings { get; init; }

    /// <summary>The SMTP server; null when none is set.</summary>
    public EmailExport? Email { get; init; }

    /// <summary>Null when the tenant keeps the defaults.</summary>
    public AlertThresholdsExport? AlertThresholds { get; init; }
}

public sealed record AgentReference(Guid Id, string Name, string Hostname);

/// <param name="Kind"><c>group</c> or <c>tag</c>.</param>
/// <param name="AgentIds">The agents that carry it.</param>
public sealed record LabelExport(Guid Id, string Kind, string Name, string Color, IReadOnlyList<Guid> AgentIds);

/// <param name="Secrets">The OAuth client and token; null without secrets (the destination is then to authorise again).</param>
public sealed record DestinationExport(Guid Id, string Name, string RootFolder, DestinationSecretsExport? Secrets);

/// <summary>The OAuth client and token of a destination, in clear in the decrypted payload only.</summary>
public sealed record DestinationSecretsExport(string ClientId, string ClientSecret, string Scope, string? TokenJson)
{
    public override string ToString() => "DestinationSecretsExport { *** }";
}

/// <param name="Path">Kept as it is: the backups already made live there.</param>
/// <param name="Password">The restic password; null without secrets.</param>
public sealed record RepositoryExport(
    Guid Id,
    Guid AgentId,
    Guid DestinationId,
    string Path,
    string? Password,
    DateTimeOffset? InitializedAt,
    IntegrityExport Integrity)
{
    public override string ToString() => $"RepositoryExport {{ Id = {Id}, Path = {Path}, Password = *** }}";
}

public sealed record IntegrityExport(bool Enabled, int IntervalDays, int SubsetPercent, bool FullMonthly);

/// <param name="Settings">The instance as the API receives it, never with its password.</param>
/// <param name="Password">The stored password; null without secrets or when there is none.</param>
/// <param name="HasPassword">Whether the source stores a password, said even without secrets.</param>
public sealed record DatabaseInstanceExport(Guid Id, Guid AgentId, DatabaseInstanceInput Settings, string? Password, bool HasPassword)
{
    public override string ToString() => $"DatabaseInstanceExport {{ Id = {Id}, AgentId = {AgentId}, Password = *** }}";
}

/// <param name="Settings">The job as the API receives it, alerts included.</param>
public sealed record JobExport(Guid Id, Guid AgentId, Guid DestinationId, JobInput Settings, RestoreTestExport RestoreTest);

public sealed record RestoreTestExport(bool Enabled, int IntervalDays, int SampleSize);

public sealed record JobTemplateExport(Guid Id, JobTemplateInput Settings);

/// <param name="Type">As the API names it (<c>email</c>, <c>webhook</c>...).</param>
/// <param name="IsDefault">The e-mail channel of the job alerts: matched with the target's own.</param>
/// <param name="UrlHost">Shown in the preview; the URL itself is a secret.</param>
/// <param name="Secrets">URL and token; null without secrets.</param>
public sealed record ChannelExport(
    Guid Id,
    string Type,
    string Name,
    bool Enabled,
    bool IsDefault,
    IReadOnlyList<string> Recipients,
    string? ChatId,
    string? UrlHost,
    ChannelSecretsExport? Secrets);

public sealed record ChannelSecretsExport(string? Url, string? Token)
{
    public override string ToString() => "ChannelSecretsExport { *** }";
}

public sealed record RuleExport(Guid Id, NotificationRuleInput Settings);

/// <param name="Event">As the API names it (<c>runFailed</c>...).</param>
/// <param name="Kind"><c>email</c> or <c>text</c>.</param>
public sealed record MessageTemplateExport(string Event, string Locale, string Kind, MessageTemplateInput Content);

/// <param name="Security"><c>none</c>, <c>startTls</c> or <c>sslOnConnect</c>.</param>
/// <param name="Password">Null without secrets or when there is none.</param>
public sealed record EmailExport(
    string Host,
    int Port,
    string Security,
    string? Username,
    string FromAddress,
    string? FromName,
    bool HasPassword,
    string? Password)
{
    public override string ToString() => $"EmailExport {{ Host = {Host}, Port = {Port}, Password = *** }}";
}

public sealed record AlertThresholdsExport(int? QuotaWarningPercent, int? LateFactor);

/// <param name="Overrides">The values entered in Administration > Brand that differ from the files.</param>
public sealed record BrandExport(IReadOnlyDictionary<string, string> Overrides, IReadOnlyList<BrandAssetExport> Assets);

/// <param name="Slot"><c>light</c>, <c>dark</c>, <c>icon</c> or <c>favicon</c>. The type is detected again on import.</param>
public sealed record BrandAssetExport(string Slot, byte[] Data);
