namespace BackupHub.Application.Configuration;

/// <summary>
/// Merge adds and changes, never deletes; replace also deletes what the file does not carry, within the exported
/// kinds only, and never a repository, a built-in template or the default e-mail channel.
/// </summary>
public enum ImportMode
{
    Merge,
    Replace,
}

/// <summary>What an import does to one entry of the target.</summary>
public enum ImportAction
{
    Add,
    Update,
    Unchanged,
    Delete,

    /// <summary>Left out, with a reason (an agent that matches none, a repository missing...): the rest is imported.</summary>
    Skip,

    /// <summary>Cannot be applied: the whole import is refused until it is solved.</summary>
    Conflict,
}

/// <summary>
/// One line of the preview. <c>Key</c> names the entry for the administrator (its name); <c>Fields</c> lists the
/// changed fields, a secret only by its field name (<c>secret</c>), never by its value.
/// </summary>
public sealed record ImportItem(
    string Kind,
    string Key,
    Guid? SourceId,
    Guid? TargetId,
    ImportAction Action,
    IReadOnlyList<string> Fields,
    string? Reason = null);

/// <summary>How an agent of the file maps to one of the target.</summary>
public enum AgentMatch
{
    /// <summary>The target has an active agent with the same identifier.</summary>
    SameId,

    /// <summary>Given by the administrator in <c>agentMap</c>.</summary>
    Mapped,

    /// <summary>No agent: its jobs, instances, repositories and labels on it are skipped (decision D1).</summary>
    Unresolved,
}

/// <param name="Candidates">Active agents of the target with the same name or host name, to propose in <c>agentMap</c>.</param>
public sealed record AgentResolution(
    Guid SourceId,
    string Name,
    string Hostname,
    Guid? TargetId,
    AgentMatch Match,
    IReadOnlyList<Guid> Candidates);

public sealed record ImportCounts(int Added, int Updated, int Unchanged, int Deleted, int Skipped, int Conflicts)
{
    public static ImportCounts Of(IEnumerable<ImportItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = items as IReadOnlyCollection<ImportItem> ?? [.. items];
        return new ImportCounts(
            list.Count(i => i.Action == ImportAction.Add),
            list.Count(i => i.Action == ImportAction.Update),
            list.Count(i => i.Action == ImportAction.Unchanged),
            list.Count(i => i.Action == ImportAction.Delete),
            list.Count(i => i.Action == ImportAction.Skip),
            list.Count(i => i.Action == ImportAction.Conflict));
    }
}

/// <summary>
/// The differences an import would make, worked out by running it in a transaction that is rolled back. The
/// <c>Fingerprint</c> names them: the import itself is refused (<c>import_preview_stale</c>) when they changed since.
/// </summary>
public sealed record ImportPreview(
    DateTimeOffset ExportedAt,
    bool IncludesSecrets,
    ImportMode Mode,
    IReadOnlyList<AgentResolution> Agents,
    IReadOnlyList<ImportItem> Items,
    ImportCounts Counts,
    bool CanApply,
    string Fingerprint);

public enum ConfigurationOutcome
{
    Done,

    /// <summary>The passphrase or another field is invalid: see <see cref="ConfigurationResult{T}.Errors"/>.</summary>
    Invalid,

    /// <summary>Not a configuration file, or one whose parameters are out of bounds.</summary>
    InvalidFile,

    /// <summary>A format or schema version this server does not read.</summary>
    UnsupportedVersion,

    /// <summary>Wrong passphrase or altered file: the two cannot be told apart (AES-GCM), on purpose.</summary>
    WrongPassphraseOrAltered,

    TooLarge,

    /// <summary>Another export or import of the tenant is running.</summary>
    Busy,

    /// <summary>At least one conflict: nothing was written.</summary>
    Conflicts,

    /// <summary>The differences are not those of the preview any more: nothing was written.</summary>
    PreviewStale,

    /// <summary>The tenant's secrets cannot be decrypted (keys lost): an export with secrets is impossible.</summary>
    KeysUnreadable,
}

public sealed record ConfigurationResult<T>(
    ConfigurationOutcome Outcome,
    T? Value = default,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    ImportPreview? Preview = null);

/// <summary>An encrypted export, with what the audit log records of it (counts only, never names nor content).</summary>
public sealed record ConfigurationExport(byte[] File, IReadOnlyDictionary<string, int> Counts)
{
    public override string ToString() => $"ConfigurationExport {{ Bytes = {File.Length} }}";
}

/// <param name="AgentMap">Agent of the file to agent of the target, for agents whose identifier differs.</param>
/// <param name="Fingerprint">The preview's, required to import.</param>
public sealed record ImportRequest(
    byte[] File,
    string Passphrase,
    ImportMode Mode,
    IReadOnlyDictionary<Guid, Guid>? AgentMap,
    string? Fingerprint = null)
{
    public override string ToString() => $"ImportRequest {{ Bytes = {File.Length}, Mode = {Mode}, Passphrase = *** }}";
}

/// <summary>
/// Encrypted export and import of the configuration of the tenant in scope (F45, S19). The TOTP check of the caller
/// is the endpoint's; this service never logs the passphrase nor the content.
/// </summary>
public interface IConfigurationTransfer
{
    Task<ConfigurationResult<ConfigurationExport>> ExportAsync(string passphrase, bool includeSecrets, CancellationToken cancellationToken);

    /// <summary>Decrypts the file and works out the differences; writes nothing.</summary>
    Task<ConfigurationResult<ImportPreview>> PreviewAsync(ImportRequest request, CancellationToken cancellationToken);

    /// <summary>Applies the import in one transaction, all or nothing, if it still matches the preview's fingerprint.</summary>
    Task<ConfigurationResult<ImportPreview>> ImportAsync(ImportRequest request, CancellationToken cancellationToken);
}

/// <summary>The limits of a configuration file, shared by the API and the codec (ADR-0017).</summary>
public static class ConfigurationLimits
{
    /// <summary>The encrypted file: 16 MiB.</summary>
    public const int MaxFileBytes = 16 * 1024 * 1024;

    public const int PassphraseMinLength = 12;

    public const int PassphraseMaxLength = 1024;
}
