using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(BackupHub.Server.IntegrationTests.Infrastructure.PostgresFixture))]

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>
/// One PostgreSQL container for the whole assembly (same major version as deploy/docker-compose.yml);
/// every test server gets its own empty database. Requires Docker, hence the <see cref="Traits.RequiresDocker"/> trait.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    private PostgreSqlContainer Container => _container ?? throw new InvalidOperationException("Container not started.");

    public async ValueTask InitializeAsync()
    {
        // Started lazily: tests that do not need Docker (and the Windows CI job) never touch it.
        await ValueTask.CompletedTask;
    }

    /// <summary>Creates an empty database and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken);
        var name = $"test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(Container.GetConnectionString()))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new NpgsqlConnectionStringBuilder(Container.GetConnectionString()) { Database = name }.ConnectionString;
    }

    /// <summary>Drops a database while the server still uses it (readiness tests).</summary>
    public async Task DropDatabaseAsync(string connectionString, CancellationToken cancellationToken)
    {
        var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private readonly SemaphoreSlim _startLock = new(1, 1);

    private async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_container is null)
            {
                // Every test server has its own database and connection pool: the default limit of 100 connections is
                // exhausted by the sheer number of test servers (the pools only release idle connections after minutes).
                var container = new PostgreSqlBuilder("postgres:18-alpine").WithCommand("-c", "max_connections=1000").Build();
                await container.StartAsync(cancellationToken);
                _container = container;
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        _startLock.Dispose();
    }
}
