namespace BackupHub.Domain.Tenants;

/// <summary>
/// An isolated owner of data (ADR-0014, SECURITY.md S19). v1 exposes a single tenant, the default one, created by
/// the migrations before the setup wizard runs.
/// </summary>
public sealed class Tenant
{
    public const int NameMaxLength = 128;

    /// <summary>Fixed id of the default tenant, like the seeded roles.</summary>
    public static readonly Guid DefaultId = new("0193a1c0-0000-7000-8000-0000000000a1");

    public const string DefaultName = "default";

    /// <summary>Creation date of the default tenant (constant, so the seed data is stable).</summary>
    public static readonly DateTimeOffset DefaultCreatedAt = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}
