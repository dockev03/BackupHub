namespace BackupHub.Domain.Security;

/// <summary>UI roles of v1 (SECURITY.md S1).</summary>
public static class Roles
{
    /// <summary>Everything.</summary>
    public const string Admin = "Admin";

    /// <summary>Read-only.</summary>
    public const string Viewer = "Viewer";

    public static IReadOnlyList<string> All { get; } = [Admin, Viewer];
}
