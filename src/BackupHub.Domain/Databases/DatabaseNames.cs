using System.Net;
using System.Text.RegularExpressions;

namespace BackupHub.Domain.Databases;

/// <summary>How the agent reaches the engine of an instance (docs/DATABASES.md, « Instances de bases »).</summary>
public enum DatabaseAccessMode
{
    /// <summary>The dump runs inside a container found by the agent's discovery (<c>docker exec</c>).</summary>
    DockerContainer,

    /// <summary>The engine runs on the agent's host: socket, or TCP on 127.0.0.1 when a port is set.</summary>
    Local,

    /// <summary>The engine is reached over the network from the agent.</summary>
    Remote,
}

/// <summary>
/// The names the API uses for engines and access modes, and the forms of the values that end up as arguments of a
/// dump command on the agent (SECURITY.md S9): nothing may start with <c>-</c> (an option) or hold a character a
/// client could read as syntax. The agent applies the same rules before running anything.
/// </summary>
public static partial class DatabaseNames
{
    public const int MaxDatabaseNameLength = 64;

    public const int MaxUsernameLength = 63;

    public const int MaxHostLength = 253;

    public const int MaxPasswordLength = 1024;

    public const int MaxFilePathLength = 4096;

    /// <summary>The engines a database source can back up (F01, F03 in 06d; SQL Server after the v1).</summary>
    public static IReadOnlySet<DatabaseEngine> SupportedEngines { get; } = new HashSet<DatabaseEngine>
    {
        DatabaseEngine.MariaDb, DatabaseEngine.MySql, DatabaseEngine.PostgreSql, DatabaseEngine.MongoDb, DatabaseEngine.Redis, DatabaseEngine.Sqlite,
    };

    /// <summary>
    /// The engines a restore can write into (F22). Redis cannot load a dump while it runs and a SQLite restore writes a
    /// file on the host (phase 07, <c>RestoreFiles</c>): both are restored by hand (docs/DATABASES.md).
    /// </summary>
    public static bool CanRestore(DatabaseEngine engine) => engine is not (DatabaseEngine.Redis or DatabaseEngine.Sqlite);

    /// <summary>The engines saved whole, as a single snapshot: a job source lists no database for them.</summary>
    public static bool IsSavedWhole(DatabaseEngine engine) => engine is DatabaseEngine.Redis or DatabaseEngine.Sqlite;

    public static string EngineName(DatabaseEngine engine) => engine switch
    {
        DatabaseEngine.MariaDb => "mariadb",
        DatabaseEngine.MySql => "mysql",
        DatabaseEngine.PostgreSql => "postgresql",
        DatabaseEngine.MongoDb => "mongodb",
        DatabaseEngine.Redis => "redis",
        DatabaseEngine.Sqlite => "sqlite",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown engine."),
    };

    public static DatabaseEngine? ParseEngine(string? name) => name switch
    {
        "mariadb" => DatabaseEngine.MariaDb,
        "mysql" => DatabaseEngine.MySql,
        "postgresql" => DatabaseEngine.PostgreSql,
        "mongodb" => DatabaseEngine.MongoDb,
        "redis" => DatabaseEngine.Redis,
        "sqlite" => DatabaseEngine.Sqlite,
        _ => null,
    };

    public static string ModeName(DatabaseAccessMode mode) => mode switch
    {
        DatabaseAccessMode.DockerContainer => "dockerContainer",
        DatabaseAccessMode.Local => "local",
        DatabaseAccessMode.Remote => "remote",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown mode."),
    };

    public static DatabaseAccessMode? ParseMode(string? name) => name switch
    {
        "dockerContainer" => DatabaseAccessMode.DockerContainer,
        "local" => DatabaseAccessMode.Local,
        "remote" => DatabaseAccessMode.Remote,
        _ => null,
    };

    /// <summary>
    /// A database name: letters, digits, <c>_</c>, <c>$</c> and <c>-</c>, 64 characters at most, never starting with
    /// <c>-</c> (an option) nor <c>_</c> (reserved: <c>_globals</c> names the PostgreSQL roles snapshot).
    /// </summary>
    public static bool IsDatabaseName(string? name) => name is not null && DatabaseName().IsMatch(name);

    /// <summary>A user name: letters, digits, <c>_</c>, <c>.</c>, <c>@</c> and <c>-</c>, never starting with <c>-</c>.</summary>
    public static bool IsUsername(string? name) => name is not null && Username().IsMatch(name);

    /// <summary>A host name (labels of letters, digits and <c>-</c>) or an IPv4 or IPv6 address, never starting with <c>-</c>.</summary>
    public static bool IsHost(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > MaxHostLength)
        {
            return false;
        }

        if (HostName().IsMatch(host))
        {
            return true;
        }

        return host.Contains(':', StringComparison.Ordinal) && IpV6().IsMatch(host) && IPAddress.TryParse(host, out _);
    }

    /// <summary>A password: 1 to 1 024 characters, no null character (it travels in an environment variable).</summary>
    public static bool IsPassword(string? password) =>
        password is { Length: > 0 and <= MaxPasswordLength } && !password.Contains('\0', StringComparison.Ordinal);

    /// <summary>
    /// The absolute path of a file on the agent's host (a SQLite database), Unix (<c>/srv/app.db</c>) or Windows
    /// (<c>C:\data\app.db</c>): no control character, no <c>.</c> or <c>..</c> segment, no trailing separator. The agent
    /// checks it again against its roots and exclusions (S4), links resolved.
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
        var segments = path[(windows ? 3 : 1)..].Split(separators);
        return segments.All(s => s.Length > 0 && s is not "." and not "..");
    }

    [GeneratedRegex(@"\A[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsAbsolute();

    [GeneratedRegex(@"\A[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.@-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Username();

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex(@"\A[0-9A-Fa-f:.]{2,45}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IpV6();
}
