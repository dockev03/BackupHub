using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackupHub.Application.Branding;
using BackupHub.Domain.Branding;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure.Branding;

/// <summary>
/// Resolves the brand from its three layers and keeps the result in memory. The cache is dropped on every change made
/// through <see cref="IBrandAdmin"/> and expires after <see cref="CacheLifetime"/>, so editing the mounted folder
/// shows up without a restart.
/// </summary>
internal sealed class BrandProvider(
    BrandFileSources files,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider) : IBrandProvider, IDisposable
{
    internal const string DatabaseSource = "database";
    internal const string DirectorySource = "directory";
    internal const string DefaultSource = "default";

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private (BrandSnapshot Snapshot, DateTimeOffset ExpiresAt)? _cached;

    public async Task<BrandSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        if (_cached is { } cached && cached.ExpiresAt > timeProvider.GetUtcNow())
        {
            return cached.Snapshot;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_cached is { } again && again.ExpiresAt > timeProvider.GetUtcNow())
            {
                return again.Snapshot;
            }

            var snapshot = await BuildAsync(cancellationToken);
            _cached = (snapshot, timeProvider.GetUtcNow() + CacheLifetime);
            return snapshot;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Called after every change of the database layer.</summary>
    public void Invalidate() => _cached = null;

    /// <summary>The values the database overrides sit on: mounted folder, then default.</summary>
    public IReadOnlyDictionary<string, string> GetBaselineValues() =>
        BrandResolver.Resolve(FileLayers(files.LoadDirectory())).Values;

    public void Dispose() => _lock.Dispose();

    private List<BrandLayer> FileLayers(BrandFileLayer? directory)
    {
        var layers = new List<BrandLayer>(2);
        if (directory is not null)
        {
            layers.Add(new BrandLayer(DirectorySource, directory.Content.Values));
        }

        layers.Add(new BrandLayer(DefaultSource, files.Embedded.Content.Values));
        return layers;
    }

    private async Task<BrandSnapshot> BuildAsync(CancellationToken cancellationToken)
    {
        var directory = files.LoadDirectory();

        IReadOnlyDictionary<string, string> overrides;
        List<BrandAsset> uploaded;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            var settings = await db.BrandSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            overrides = settings?.GetOverrides() ?? new Dictionary<string, string>();
            uploaded = await db.BrandAssets.AsNoTracking().ToListAsync(cancellationToken);
        }

        // A stored value that no longer validates (rules tightened since) is skipped rather than served.
        var validOverrides = overrides
            .Where(o => BrandFields.Find(o.Key) is { } field && field.Validate(o.Value) is null)
            .ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal);

        var layers = new List<BrandLayer> { new(DatabaseSource, validOverrides) };
        layers.AddRange(FileLayers(directory));
        var resolved = BrandResolver.Resolve(layers);

        var sources = new Dictionary<string, string>(resolved.Sources, StringComparer.Ordinal);
        var assets = new Dictionary<string, BrandAssetContent>(StringComparer.Ordinal);
        var logoNames = new Dictionary<BrandAssetSlot, string>();
        foreach (var slot in Enum.GetValues<BrandAssetSlot>())
        {
            var (name, contentType, data, source) = ChooseAsset(slot, uploaded, directory);
            // Two slots can end up with the same name and different content (a mounted brand.json naming the
            // default file of another slot): keep them apart.
            if (assets.TryGetValue(name, out var existing) && !existing.Data.AsSpan().SequenceEqual(data))
            {
                name = $"{slot.Name()}-{name}";
            }

            assets[name] = new BrandAssetContent(name, contentType, data, ETagOf(data));
            logoNames[slot] = name;
            sources[$"logo.{slot.Name()}"] = source;
        }

        var logos = new BrandLogos(logoNames[BrandAssetSlot.Light], logoNames[BrandAssetSlot.Dark], logoNames[BrandAssetSlot.Icon], logoNames[BrandAssetSlot.Favicon]);
        var version = VersionOf(resolved.Values, logoNames, assets);
        return new BrandSnapshot(BrandDocument.From(resolved.Values, logos, version), assets, sources);
    }

    private (string Name, string ContentType, byte[] Data, string Source) ChooseAsset(BrandAssetSlot slot, List<BrandAsset> uploaded, BrandFileLayer? directory)
    {
        var custom = uploaded.FirstOrDefault(a => a.Slot == slot);
        if (custom is not null)
        {
            return (custom.FileName, custom.ContentType, custom.Data, DatabaseSource);
        }

        if (directory is not null && directory.Assets.TryGetValue(slot, out var mounted))
        {
            return (mounted.FileName, mounted.Inspection.ContentType!, mounted.Data, DirectorySource);
        }

        var builtIn = files.Embedded.Assets[slot];
        return (builtIn.FileName, builtIn.Inspection.ContentType!, builtIn.Data, DefaultSource);
    }

    private static string ETagOf(byte[] data) => $"\"{Convert.ToHexStringLower(SHA256.HashData(data))[..16]}\"";

    private static string VersionOf(IReadOnlyDictionary<string, string> values, Dictionary<BrandAssetSlot, string> logoNames, Dictionary<string, BrandAssetContent> assets)
    {
        var text = new StringBuilder(JsonSerializer.Serialize(values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList()));
        foreach (var (slot, name) in logoNames.OrderBy(l => l.Key))
        {
            text.Append('|').Append(slot).Append(':').Append(name).Append(':').Append(assets[name].ETag);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }
}
