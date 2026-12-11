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
        var postgres = tool is DatabaseTool.PgDump or DatabaseTool.PgDumpAll or DatabaseTool.Psql or DatabaseTool.PgRestore;
        if (OperatingSystem.IsWindows())
        {
            var file = name + ".exe";
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var folders = postgres
                ? VersionFolders(Path.Combine(programs, "PostgreSQL"), "*")
                : tool is DatabaseTool.MariaDbDump or DatabaseTool.MariaDb
                    ? VersionFolders(programs, "MariaDB *")
                    : VersionFolders(Path.Combine(programs, "MySQL"), "MySQL Server *");
            return folders.Select(folder => Path.Combine(folder, "bin", file));
        }

        var directories = OperatingSystem.IsMacOS()
            ? postgres
                ? new[] { "/opt/homebrew/bin", "/usr/local/bin", "/opt/homebrew/opt/libpq/bin", "/usr/local/opt/libpq/bin", "/Applications/Postgres.app/Contents/Versions/latest/bin" }
                : ["/opt/homebrew/bin", "/usr/local/bin", "/opt/homebrew/opt/mysql-client/bin", "/usr/local/opt/mysql-client/bin", "/opt/homebrew/opt/mariadb/bin", "/usr/local/mysql/bin"]
            : postgres
                ? ["/usr/bin", "/usr/local/bin", "/usr/local/pgsql/bin"]
                : ["/usr/bin", "/usr/local/bin"];
        return directories.Select(directory => Path.Combine(directory, name));
    }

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
}
