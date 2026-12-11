using System.Net;
using System.Text.RegularExpressions;
using BackupHub.Agent.Docker;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Databases;

/// <summary>
/// A database source of a job, checked by the agent (SECURITY.md S9): the server sends parameters only, and every one
/// that ends up as an argument of a client must keep the forms below (nothing starts with <c>-</c>, no character a
/// client could read as syntax). The same rules as the server's, applied again here.
/// </summary>
public sealed partial record DatabaseTarget(
    Guid InstanceId,
    DbEngine Engine,
    DbAccessMode Mode,
    string? ContainerId,
    string? Host,
    int Port,
    bool CredentialsFromContainer,
    IReadOnlyList<string> Databases,
    string? Username,
    bool HasPassword)
{
    public const int MaxDatabases = 64;

    public const int MaxPasswordLength = 1024;

    /// <summary>The engines this agent dumps; MongoDB and Redis come with 06d.</summary>
    public static bool IsSupported(DbEngine engine) => engine is DbEngine.Mariadb or DbEngine.Mysql or DbEngine.Postgresql;

    /// <summary>The name of the engine in the snapshot's file name (<c>mariadb/&lt;instance&gt;/&lt;base&gt;.sql</c>).</summary>
    public string EngineName => Engine switch
    {
        DbEngine.Mariadb => "mariadb",
        DbEngine.Mysql => "mysql",
        DbEngine.Postgresql => "postgresql",
        _ => "unknown",
    };

    /// <returns>Null with <paramref name="error"/> when anything does not fit: the run is refused before any secret is asked.</returns>
    public static DatabaseTarget? TryCreate(DatabaseSource source, out string error)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Guid.TryParse(source.InstanceId, out var instanceId) || instanceId == Guid.Empty)
        {
            error = "A database source has no valid instance id.";
            return null;
        }

        if (source.Engine == DbEngine.Unspecified && source.Mode == DbAccessMode.Unspecified)
        {
            error = $"The database instance {instanceId} no longer exists on the server.";
            return null;
        }

        if (!IsSupported(source.Engine))
        {
            error = $"The database instance {instanceId} uses an engine this agent does not back up yet: update the agent.";
            return null;
        }

        error = source.Mode switch
        {
            DbAccessMode.DockerContainer when !DockerNames.IsContainerId(source.ContainerId) => "a container id",
            DbAccessMode.DockerContainer or DbAccessMode.Local when source.Host.Length > 0 => "no host",
            DbAccessMode.Remote when !IsHost(source.Host) => "a valid host",
            DbAccessMode.Local or DbAccessMode.Remote when source.ContainerId.Length > 0 => "no container",
            DbAccessMode.Local or DbAccessMode.Remote when source.CredentialsFromContainer => "no credentials from a container",
            DbAccessMode.DockerContainer or DbAccessMode.Local or DbAccessMode.Remote => string.Empty,
            _ => "a known access mode",
        };
        if (error.Length == 0)
        {
            error = source.Port > 65535 ? "a port between 1 and 65535"
                : source.Username.Length > 0 && !IsUsername(source.Username) ? "a valid user name"
                : source.CredentialsFromContainer && source.HasPassword ? "either the container's credentials or a stored password"
                : source.Databases.Count > MaxDatabases ? $"at most {MaxDatabases} databases"
                : source.Databases.Any(d => !IsDatabaseName(d)) ? "valid database names"
                : string.Empty;
        }

        if (error.Length > 0)
        {
            error = $"The database source of instance {instanceId} is refused by the agent: it needs {error}.";
            return null;
        }

        return new DatabaseTarget(
            instanceId,
            source.Engine,
            source.Mode,
            source.Mode == DbAccessMode.DockerContainer ? source.ContainerId : null,
            source.Mode == DbAccessMode.Remote ? source.Host : null,
            (int)source.Port,
            source.CredentialsFromContainer,
            [.. source.Databases.Distinct(StringComparer.Ordinal)],
            source.Username.Length > 0 ? source.Username : null,
            source.HasPassword);
    }

    /// <summary>
    /// Letters, digits, <c>_</c>, <c>$</c> and <c>-</c>, 64 characters at most, never starting with <c>-</c> (an option)
    /// nor <c>_</c> (<c>_globals</c> names the PostgreSQL roles snapshot). No <c>=</c>: <c>pg_dump --dbname</c> would
    /// read it as a connection string.
    /// </summary>
    public static bool IsDatabaseName(string? name) => name is not null && DatabaseName().IsMatch(name);

    public static bool IsUsername(string? name) => name is not null && UsernameForm().IsMatch(name);

    public static bool IsHost(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253)
        {
            return false;
        }

        return HostName().IsMatch(host)
            || (host.Contains(':', StringComparison.Ordinal) && IpV6().IsMatch(host) && IPAddress.TryParse(host, out _));
    }

    public static bool IsPassword(string? password) =>
        password is { Length: > 0 and <= MaxPasswordLength } && !password.Contains('\0', StringComparison.Ordinal);

    [GeneratedRegex(@"\A[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.@-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameForm();

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex(@"\A[0-9A-Fa-f:.]{2,45}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IpV6();
}
