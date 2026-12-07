namespace BackupHub.Server.IntegrationTests.Infrastructure;

public static class Traits
{
    public const string Category = "Category";

    /// <summary>Needs a Linux Docker engine (Testcontainers). Excluded from the Windows CI job.</summary>
    public const string RequiresDocker = "RequiresDocker";
}
