using BackupHub.Infrastructure.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace BackupHub.Infrastructure.Persistence;

/// <summary>
/// Used by <c>dotnet ef migrations add</c> only. Generating a migration never opens a connection,
/// so the connection string below is a placeholder without credentials.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<BackupHubDbContext>
{
    public BackupHubDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<BackupHubDbContext>()
            .UseNpgsql("Host=localhost;Database=backuphub_design")
            .Options;
        return new BackupHubDbContext(options, new UnresolvedTenantContext());
    }
}
