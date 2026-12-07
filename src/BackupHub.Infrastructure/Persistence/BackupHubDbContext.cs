using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Persistence;

/// <summary>Main EF Core context. Entities are added phase by phase.</summary>
public sealed class BackupHubDbContext(DbContextOptions<BackupHubDbContext> options) : DbContext(options);
