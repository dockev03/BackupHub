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

    /// <summary>The engines a database source can back up today; MongoDB and Redis come with 06d.</summary>
    public static IReadOnlySet<DatabaseEngine> SupportedEngines { get; } = new HashSet<DatabaseEngine>
    {
        DatabaseEngine.MariaDb, DatabaseEngine.MySql, DatabaseEngine.PostgreSql,
    };

    public static string EngineName(DatabaseEngine engine) => engine switch
    {
        DatabaseEngine.MariaDb => "mariadb",
        DatabaseEngine.MySql => "mysql",
        DatabaseEngine.PostgreSql => "postgresql",
        DatabaseEngine.MongoDb => "mongodb",
        DatabaseEngine.Redis => "redis",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown engine."),
    };

    public static DatabaseEngine? ParseEngine(string? name) => name switch
    {
        "mariadb" => DatabaseEngine.MariaDb,
        "mysql" => DatabaseEngine.MySql,
        "postgresql" => DatabaseEngine.PostgreSql,
        "mongodb" => DatabaseEngine.MongoDb,
        "redis" => DatabaseEngine.Redis,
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

    [GeneratedRegex(@"\A[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.@-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Username();

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex(@"\A[0-9A-Fa-f:.]{2,45}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IpV6();
}
