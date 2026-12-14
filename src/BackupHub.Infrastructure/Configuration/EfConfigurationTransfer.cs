using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Application.Configuration;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Branding;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Configuration;

/// <summary>
/// Encrypted export and import of the tenant's configuration (F45, ADR-0017). One operation at a time per tenant: the
/// key derivation is costly on purpose, and two imports at once would compare against a moving target. An import is
/// always run in a transaction: rolled back for the preview, committed only when nothing conflicts and the differences
/// are still those the administrator saw. Neither the passphrase nor the content is ever logged or kept.
/// </summary>
internal sealed class EfConfigurationTransfer(
    BackupHubDbContext db,
    ConfigurationReader reader,
    ConfigurationApplier applier,
    ITenantContext tenant,
    IScheduleSync scheduleSync,
    BrandProvider brandProvider,
    TimeProvider timeProvider,
    KdfParameters kdf) : IConfigurationTransfer
{
    /// <summary>Strict reading: a property the schema does not know refuses the file.</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    public async Task<ConfigurationResult<ConfigurationExport>> ExportAsync(string passphrase, bool includeSecrets, CancellationToken cancellationToken)
    {
        if (!ConfigurationFileCodec.TryValidatePassphrase(passphrase, out var error))
        {
            return new ConfigurationResult<ConfigurationExport>(ConfigurationOutcome.Invalid, Errors: new Dictionary<string, string[]> { ["passphrase"] = [error] });
        }

        var gate = Locks.GetOrAdd(tenant.TenantId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken))
        {
            return new ConfigurationResult<ConfigurationExport>(ConfigurationOutcome.Busy);
        }

        try
        {
            ConfigurationPayload payload;
            try
            {
                payload = await reader.ReadAsync(includeSecrets, timeProvider.GetUtcNow(), cancellationToken);
            }
            catch (CryptographicException)
            {
                return new ConfigurationResult<ConfigurationExport>(ConfigurationOutcome.KeysUnreadable);
            }

            var content = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
            try
            {
                var file = ConfigurationFileCodec.Encrypt(content, passphrase, includeSecrets, kdf);
                return new ConfigurationResult<ConfigurationExport>(ConfigurationOutcome.Done, new ConfigurationExport(file, Counts(payload)));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(content);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<ConfigurationResult<ImportPreview>> PreviewAsync(ImportRequest request, CancellationToken cancellationToken) =>
        RunImportAsync(request, apply: false, cancellationToken);

    public Task<ConfigurationResult<ImportPreview>> ImportAsync(ImportRequest request, CancellationToken cancellationToken) =>
        RunImportAsync(request, apply: true, cancellationToken);

    /// <summary>What the audit log keeps of an export: the number of entries of each kind.</summary>
    public static IReadOnlyDictionary<string, int> Counts(ConfigurationPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [ImportKinds.Label] = payload.Labels.Count,
            [ImportKinds.Destination] = payload.Destinations.Count,
            [ImportKinds.Repository] = payload.Repositories.Count,
            [ImportKinds.DatabaseInstance] = payload.DatabaseInstances.Count,
            [ImportKinds.Job] = payload.Jobs.Count,
            [ImportKinds.JobTemplate] = payload.JobTemplates.Count,
            [ImportKinds.Channel] = payload.Channels.Count,
            [ImportKinds.Rule] = payload.Rules.Count,
            [ImportKinds.MessageTemplate] = payload.MessageTemplates.Count,
        };
    }

    private async Task<ConfigurationResult<ImportPreview>> RunImportAsync(ImportRequest request, bool apply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.Passphrase) || request.Passphrase.Length > ConfigurationFileCodec.PassphraseMaxLength)
        {
            return new ConfigurationResult<ImportPreview>(ConfigurationOutcome.Invalid, Errors: new Dictionary<string, string[]> { ["passphrase"] = ["The passphrase of the file is required."] });
        }

        if (request.File.Length > ConfigurationFileCodec.MaxFileBytes)
        {
            return new ConfigurationResult<ImportPreview>(ConfigurationOutcome.TooLarge);
        }

        var gate = Locks.GetOrAdd(tenant.TenantId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken))
        {
            return new ConfigurationResult<ImportPreview>(ConfigurationOutcome.Busy);
        }

        try
        {
            var (source, failure) = Read(request);
            if (source is null)
            {
                return new ConfigurationResult<ImportPreview>(failure);
            }

            ConfigurationPayload target;
            try
            {
                target = await reader.ReadAsync(source.IncludesSecrets, timeProvider.GetUtcNow(), cancellationToken);
            }
            catch (CryptographicException)
            {
                return new ConfigurationResult<ImportPreview>(ConfigurationOutcome.KeysUnreadable);
            }

            var agents = await db.Agents.AsNoTracking()
                .Select(a => new TargetAgent(a.Id, a.Name, a.Hostname, a.Status == AgentStatus.Active))
                .ToListAsync(cancellationToken);
            var plan = ImportPlanner.Plan(source, target, agents, request.Mode, request.AgentMap);

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            ConfigurationApplier.Result result;
            try
            {
                result = await applier.ApplyAsync(source, plan, request.Mode, cancellationToken);
            }
            catch
            {
                db.ChangeTracker.Clear();
                await transaction.RollbackAsync(CancellationToken.None);
                throw;
            }

            var preview = Preview(source, plan, result.Items, request, TargetHash(target));
            var outcome = !apply ? ConfigurationOutcome.Done
                : !preview.CanApply ? ConfigurationOutcome.Conflicts
                : !string.Equals(preview.Fingerprint, request.Fingerprint, StringComparison.Ordinal) ? ConfigurationOutcome.PreviewStale
                : ConfigurationOutcome.Done;
            db.ChangeTracker.Clear();
            if (!apply || outcome != ConfigurationOutcome.Done)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new ConfigurationResult<ImportPreview>(outcome, preview, Preview: preview);
            }

            await transaction.CommitAsync(cancellationToken);
            foreach (var agent in result.Agents)
            {
                scheduleSync.Request(tenant.TenantId, agent);
            }

            if (result.BrandChanged)
            {
                brandProvider.Invalidate();
            }

            return new ConfigurationResult<ImportPreview>(ConfigurationOutcome.Done, preview, Preview: preview);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The decrypted, well-formed payload, or null and why.</summary>
    private static (ConfigurationPayload? Payload, ConfigurationOutcome Failure) Read(ImportRequest request)
    {
        byte[] content;
        ConfigurationFileHeader header;
        try
        {
            content = ConfigurationFileCodec.Decrypt(request.File, request.Passphrase, out header);
        }
        catch (ConfigurationFileException exception)
        {
            return (null, exception.Outcome);
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (!document.RootElement.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var schema)
                || schema != ConfigurationPayload.CurrentSchemaVersion)
            {
                return (null, ConfigurationOutcome.UnsupportedVersion);
            }

            var payload = document.Deserialize<ConfigurationPayload>(Json);
            if (payload is null || payload.IncludesSecrets != header.IncludesSecrets || !PayloadShape.IsValid(payload))
            {
                return (null, ConfigurationOutcome.InvalidFile);
            }

            return (payload, ConfigurationOutcome.Done);
        }
        catch (JsonException)
        {
            return (null, ConfigurationOutcome.InvalidFile);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    private static ImportPreview Preview(ConfigurationPayload source, ImportPlan plan, IReadOnlyList<ImportItem> items, ImportRequest request, string target)
    {
        var counts = ImportCounts.Of(items);
        var canApply = counts.Conflicts == 0;
        var fingerprint = Fingerprint(request, target, plan.Agents, items);
        return new ImportPreview(source.ExportedAt, source.IncludesSecrets, request.Mode, plan.Agents, items, counts, canApply, fingerprint);
    }

    /// <summary>SHA-256 of the target configuration as read before the import, its read time left out.</summary>
    private static string TargetHash(ConfigurationPayload target)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(target with { ExportedAt = default }, Json);
        try
        {
            return Convert.ToHexStringLower(SHA256.HashData(content));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    /// <summary>
    /// SHA-256 of the file, the target configuration, the mode, the agents' resolution and every entry: any change of
    /// the target between the preview and the import changes it.
    /// </summary>
    private static string Fingerprint(ImportRequest request, string target, IReadOnlyList<AgentResolution> agents, IReadOnlyList<ImportItem> items)
    {
        var state = JsonSerializer.SerializeToUtf8Bytes(new
        {
            file = Convert.ToHexStringLower(SHA256.HashData(request.File)),
            target,
            mode = request.Mode,
            agents = agents.Select(a => new { a.SourceId, a.TargetId, a.Match }),
            items,
        }, JsonSerializerOptions.Web);
        return Convert.ToHexStringLower(SHA256.HashData(state));
    }
}
