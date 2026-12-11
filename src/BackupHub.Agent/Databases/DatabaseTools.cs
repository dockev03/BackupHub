using BackupHub.Agent.Configuration;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Databases;

/// <summary>The clients of the engines the agent may run: a closed set (SECURITY.md S9, S10).</summary>
public enum DatabaseTool
{
    MariaDbDump,
    MariaDb,
    MySqlDump,
    MySql,
    PgDump,
    PgDumpAll,
    Psql,
    PgRestore,
    MongoDump,
    MongoRestore,
    MongoShell,
    RedisCli,
    Sqlite3,
}

/// <summary>
/// Where the engines' clients are on the host, for the local and remote instances: the path set in
/// <c>databases.tools</c> of <c>agent.json</c>, otherwise the first existing file of a fixed list of usual places.
/// Never the PATH: what runs is decided on the machine. In a container, the client of the image runs (<c>docker exec</c>).
/// </summary>
public sealed class DatabaseTools(IOptions<AgentOptions> options)
{
    private static readonly Dictionary<DatabaseTool, string> ToolNames = new()
    {
        [DatabaseTool.MariaDbDump] = "mariadb-dump",
        [DatabaseTool.MariaDb] = "mariadb",
        [DatabaseTool.MySqlDump] = "mysqldump",
        [DatabaseTool.MySql] = "mysql",
        [DatabaseTool.PgDump] = "pg_dump",
        [DatabaseTool.PgDumpAll] = "pg_dumpall",
        [DatabaseTool.Psql] = "psql",
        [DatabaseTool.PgRestore] = "pg_restore",
        [DatabaseTool.MongoDump] = "mongodump",
        [DatabaseTool.MongoRestore] = "mongorestore",
        [DatabaseTool.MongoShell] = "mongosh",
        [DatabaseTool.RedisCli] = "redis-cli",
        [DatabaseTool.Sqlite3] = "sqlite3",
    };

    /// <summary>The names accepted in <c>databases.tools</c>.</summary>
    public static IEnumerable<string> Names => ToolNames.Values;

    /// <summary>The command name, as in the images and in <c>databases.tools</c>.</summary>
    public static string Name(DatabaseTool tool) => ToolNames[tool];

    public static DatabaseTool? Parse(string? name) =>
        ToolNames.FirstOrDefault(pair => string.Equals(pair.Value, name, StringComparison.Ordinal)) is { Value: not null } found ? found.Key : null;

    /// <summary>The configured path, or the first usual place where the client exists; null when there is none.</summary>
    public string? PathOf(DatabaseTool tool)
    {
        if (options.Value.Databases.Tools.TryGetValue(Name(tool), out var configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        return Candidates(tool).FirstOrDefault(File.Exists);
    }

    /// <summary>The usual places of a client on this system, in the order they are tried.</summary>
    public static IEnumerable<string> Candidates(DatabaseTool tool)
    {
        var name = Name(tool);
        var family = FamilyOf(tool);
        if (OperatingSystem.IsWindows())
        {
            var file = name + ".exe";
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var folders = family switch
            {
                Family.Postgres => VersionFolders(Path.Combine(programs, "PostgreSQL"), "*").Select(f => Path.Combine(f, "bin")),
                Family.MariaDb => VersionFolders(programs, "MariaDB *").Select(f => Path.Combine(f, "bin")),
                Family.MySql => VersionFolders(Path.Combine(programs, "MySQL"), "MySQL Server *").Select(f => Path.Combine(f, "bin")),
                // The MongoDB Database Tools and the shell come as separate installers.
                Family.Mongo when tool == DatabaseTool.MongoShell => [Path.Combine(programs, "mongosh")],
                Family.Mongo => VersionFolders(Path.Combine(programs, "MongoDB", "Tools"), "*").Select(f => Path.Combine(f, "bin")),
                Family.Redis => [Path.Combine(programs, "Redis")],
                // No usual place for sqlite3 under Windows: databases.tools names it.
                _ => [],
            };
            return folders.Select(folder => Path.Combine(folder, file));
        }

        var directories = OperatingSystem.IsMacOS()
            ? family switch
            {
                Family.Postgres => new[] { "/opt/homebrew/bin", "/usr/local/bin", "/opt/homebrew/opt/libpq/bin", "/usr/local/opt/libpq/bin", "/Applications/Postgres.app/Contents/Versions/latest/bin" },
                Family.MariaDb or Family.MySql => ["/opt/homebrew/bin", "/usr/local/bin", "/opt/homebrew/opt/mysql-client/bin", "/usr/local/opt/mysql-client/bin", "/opt/homebrew/opt/mariadb/bin", "/usr/local/mysql/bin"],
                // sqlite3 ships with macOS in /usr/bin; Homebrew's comes first when installed.
                Family.Sqlite => ["/opt/homebrew/opt/sqlite/bin", "/usr/local/opt/sqlite/bin", "/usr/bin"],
                _ => ["/opt/homebrew/bin", "/usr/local/bin"],
            }
            : family == Family.Postgres
                ? ["/usr/bin", "/usr/local/bin", "/usr/local/pgsql/bin"]
                : ["/usr/bin", "/usr/local/bin"];
        return directories.Select(directory => Path.Combine(directory, name));
    }

    private static Family FamilyOf(DatabaseTool tool) => tool switch
    {
        DatabaseTool.PgDump or DatabaseTool.PgDumpAll or DatabaseTool.Psql or DatabaseTool.PgRestore => Family.Postgres,
        DatabaseTool.MariaDbDump or DatabaseTool.MariaDb => Family.MariaDb,
        DatabaseTool.MySqlDump or DatabaseTool.MySql => Family.MySql,
        DatabaseTool.MongoDump or DatabaseTool.MongoRestore or DatabaseTool.MongoShell => Family.Mongo,
        DatabaseTool.RedisCli => Family.Redis,
        _ => Family.Sqlite,
    };

    /// <summary>The sub-folders of <paramref name="parent"/> matching the pattern, highest version first.</summary>
    private static string[] VersionFolders(string parent, string pattern)
    {
        if (!Directory.Exists(parent))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateDirectories(parent, pattern)
                .OrderByDescending(VersionOf)
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Version VersionOf(string folder)
    {
        var digits = new string(Path.GetFileName(folder).SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray());
        if (!digits.Contains('.', StringComparison.Ordinal))
        {
            digits += ".0";
        }

        return Version.TryParse(digits.TrimEnd('.'), out var version) ? version : new Version(0, 0);
    }

    private enum Family
    {
        Postgres,
        MariaDb,
        MySql,
        Mongo,
        Redis,
        Sqlite,
    }
}
