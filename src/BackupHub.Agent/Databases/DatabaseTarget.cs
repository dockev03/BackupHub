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
    bool HasPassword,
    string? FilePath = null)
{
    public const int MaxDatabases = 64;

    public const int MaxPasswordLength = 1024;

    public const int MaxFilePathLength = 4096;

    /// <summary>The engines this agent dumps (F01, F03).</summary>
    public static bool IsSupported(DbEngine engine) =>
        engine is DbEngine.Mariadb or DbEngine.Mysql or DbEngine.Postgresql or DbEngine.Mongodb or DbEngine.Redis or DbEngine.Sqlite;

    /// <summary>
    /// Redis (one RDB file) and SQLite (one file) are saved whole, as a single snapshot named <see cref="WholeName"/>:
    /// a source lists no database for them.
    /// </summary>
    public static bool IsSavedWhole(DbEngine engine) => engine is DbEngine.Redis or DbEngine.Sqlite;

    /// <summary>The database name of the single snapshot of an engine saved whole: <c>_all</c> for Redis, <c>main</c> for SQLite.</summary>
    public static string WholeName(DbEngine engine) => engine == DbEngine.Sqlite ? "main" : "_all";

    /// <summary>The name of the engine in the snapshot's file name (<c>mariadb/&lt;instance&gt;/&lt;base&gt;.sql</c>).</summary>
    public string EngineName => Engine switch
    {
        DbEngine.Mariadb => "mariadb",
        DbEngine.Mysql => "mysql",
        DbEngine.Postgresql => "postgresql",
        DbEngine.Mongodb => "mongodb",
        DbEngine.Redis => "redis",
        DbEngine.Sqlite => "sqlite",
        _ => "unknown",
    };

    /// <summary>The databases to back up when the source names them; for an engine saved whole, its single name.</summary>
    public IReadOnlyList<string> NamedDatabases => IsSavedWhole(Engine) ? [WholeName(Engine)] : Databases;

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
                : source.Databases.Any(d => !IsDatabaseName(source.Engine, d)) ? "valid database names"
                : IsSavedWhole(source.Engine) && source.Databases.Count > 0 ? "no list of databases (the instance is saved whole)"
                : source.Engine == DbEngine.Sqlite ? SqliteError(source)
                : source.FilePath.Length > 0 ? "no file path (SQLite only)"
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
            source.HasPassword,
            source.Engine == DbEngine.Sqlite ? source.FilePath : null);
    }

    /// <summary>
    /// The database names an engine accepts: <see cref="IsDatabaseName(string)"/>, and no <c>$</c> for MongoDB (forbidden
    /// in its names, and the variable mark of <c>mongorestore --nsFrom</c> / <c>--nsTo</c>).
    /// </summary>
    public static bool IsDatabaseName(DbEngine engine, string? name) =>
        IsDatabaseName(name) && (engine != DbEngine.Mongodb || !name!.Contains('$', StringComparison.Ordinal));

    /// <summary>
    /// The absolute path of a file, Unix or Windows (<c>C:\...</c>): no control character, no <c>.</c> or <c>..</c>
    /// segment. The roots and exclusions are checked by the backup itself (<c>PathGuard.ResolveSource</c>, S4).
    /// </summary>
    public static bool IsFilePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxFilePathLength || path.Any(char.IsControl))
        {
            return false;
        }

        var windows = WindowsAbsolute().IsMatch(path);
        if (!windows && path[0] != '/')
        {
            return false;
        }

        var separators = windows ? new[] { '\\', '/' } : ['/'];
        return path[(windows ? 3 : 1)..].Split(separators).All(segment => segment.Length > 0 && segment is not "." and not "..");
    }

    /// <summary>A SQLite instance is a file on this host: local mode and a path, nothing a server connection would need.</summary>
    private static string SqliteError(DatabaseSource source) =>
        source.Mode != DbAccessMode.Local ? "the local mode (a SQLite file is on this host)"
        : !IsFilePath(source.FilePath) ? "the absolute path of the database file"
        : source.Port > 0 || source.Username.Length > 0 || source.HasPassword ? "no port, user nor password (SQLite)"
        : string.Empty;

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

    [GeneratedRegex(@"\A[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsAbsolute();

    [GeneratedRegex(@"\A[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.@-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameForm();

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex(@"\A[0-9A-Fa-f:.]{2,45}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IpV6();
}
