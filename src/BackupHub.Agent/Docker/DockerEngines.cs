using System.Text.RegularExpressions;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Docker;

/// <summary>
/// Recognizes a database engine from a container's image and tells, from the NAMES of its environment variables only,
/// whether the container holds credentials the agent could use (docs/DATABASES.md, « Découverte automatique »).
/// </summary>
public static partial class DockerEngines
{
    /// <summary>Last segment of the image repository (official images, Bitnami, PostGIS...) and its engine.</summary>
    private static readonly Dictionary<string, DbEngine> ImageEngines = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mariadb"] = DbEngine.Mariadb,
        ["mysql"] = DbEngine.Mysql,
        ["mysql-server"] = DbEngine.Mysql,
        ["postgres"] = DbEngine.Postgresql,
        ["postgresql"] = DbEngine.Postgresql,
        ["postgis"] = DbEngine.Postgresql,
        ["mongo"] = DbEngine.Mongodb,
        ["mongodb"] = DbEngine.Mongodb,
        ["redis"] = DbEngine.Redis,
    };

    /// <summary>
    /// Each engine's ways of holding credentials: every variable of one set must be present. A <c>_FILE</c> variant does
    /// not count (06a-3): its value is inside the container, which the agent does not read (S10). Official images first,
    /// then Bitnami's.
    /// </summary>
    private static readonly Dictionary<DbEngine, string[][]> CredentialSets = new()
    {
        [DbEngine.Mariadb] =
        [
            ["MARIADB_ROOT_PASSWORD"], ["MYSQL_ROOT_PASSWORD"],
            ["MARIADB_USER", "MARIADB_PASSWORD"], ["MYSQL_USER", "MYSQL_PASSWORD"],
        ],
        [DbEngine.Mysql] = [["MYSQL_ROOT_PASSWORD"], ["MYSQL_USER", "MYSQL_PASSWORD"]],
        [DbEngine.Postgresql] = [["POSTGRES_PASSWORD"], ["POSTGRESQL_POSTGRES_PASSWORD"], ["POSTGRESQL_USERNAME", "POSTGRESQL_PASSWORD"]],
        [DbEngine.Mongodb] = [["MONGO_INITDB_ROOT_USERNAME", "MONGO_INITDB_ROOT_PASSWORD"], ["MONGODB_ROOT_PASSWORD"]],
        [DbEngine.Redis] = [["REDIS_PASSWORD"]],
    };

    /// <summary>The engine of an image, and the version its tag gives (empty when absent, <c>latest</c> or odd).</summary>
    public static (DbEngine Engine, string Version) Detect(string image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var reference = image.Split('@')[0];
        var segment = reference[(reference.LastIndexOf('/') + 1)..];
        var colon = segment.IndexOf(':', StringComparison.Ordinal);
        var repository = colon < 0 ? segment : segment[..colon];
        var tag = colon < 0 ? string.Empty : segment[(colon + 1)..];
        if (!ImageEngines.TryGetValue(repository, out var engine))
        {
            return (DbEngine.Unspecified, string.Empty);
        }

        var version = tag == "latest" || !Tag().IsMatch(tag) ? string.Empty : tag;
        return (engine, version);
    }

    /// <summary>The port the engine listens on in its image.</summary>
    public static uint DefaultPort(DbEngine engine) => engine switch
    {
        DbEngine.Mariadb or DbEngine.Mysql => 3306,
        DbEngine.Postgresql => 5432,
        DbEngine.Mongodb => 27017,
        DbEngine.Redis => 6379,
        _ => 0,
    };

    /// <summary>
    /// The engine's port when the image exposes it or exposes nothing; otherwise the lowest TCP port exposed
    /// (<c>"5433/tcp"</c> keys of <c>Config.ExposedPorts</c>).
    /// </summary>
    public static uint Port(DbEngine engine, IEnumerable<string> exposedPorts)
    {
        ArgumentNullException.ThrowIfNull(exposedPorts);
        var tcp = exposedPorts
            .Where(p => p.EndsWith("/tcp", StringComparison.Ordinal))
            .Select(p => uint.TryParse(p[..^4], out var port) && port is > 0 and <= 65535 ? port : 0)
            .Where(p => p > 0)
            .ToList();
        var standard = DefaultPort(engine);
        return tcp.Count == 0 || tcp.Contains(standard) ? standard : tcp.Min();
    }

    /// <summary>True when the variable names hold one complete set of credentials of the engine.</summary>
    public static bool HasCredentials(DbEngine engine, IReadOnlySet<string> variableNames)
    {
        ArgumentNullException.ThrowIfNull(variableNames);
        return CredentialSets.TryGetValue(engine, out var sets)
            && sets.Any(set => set.All(variableNames.Contains));
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}
