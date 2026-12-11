using System.Globalization;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Databases;

/// <summary>A command the agent runs or hands to <c>restic --stdin-from-command</c>: started without a shell, each argument as is.</summary>
/// <param name="Environment">Variables added to the process: the password (<c>MYSQL_PWD</c>, <c>PGPASSWORD</c>), never in <paramref name="Arguments"/>.</param>
public sealed record DatabaseCommand(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment)
{
    public override string ToString() => $"DatabaseCommand {{ Executable = {Executable}, *** }}";
}

/// <summary>
/// The internal templates of the dump commands, per engine (docs/DATABASES.md, SECURITY.md S9): nothing comes from
/// the server but checked parameters (<see cref="DatabaseTarget"/>), and the password only travels in the environment.
/// In a container the client of the image runs through <c>docker exec --env VARIABLE</c>, the value coming from the
/// docker process's environment; on the host the client found by <see cref="DatabaseTools"/> runs.
/// </summary>
public static class DumpCommands
{
    /// <summary>MariaDB and MySQL databases never dumped by « all databases ».</summary>
    public static readonly IReadOnlySet<string> MySqlSystemDatabases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "information_schema", "performance_schema", "sys", "mysql",
    };

    /// <summary>The snapshot of the PostgreSQL roles (<c>pg_dumpall --globals-only</c>): a name no database can have.</summary>
    public const string GlobalsName = "_globals";

    public const string PostgresListQuery = "SELECT datname FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY datname";

    public static string PasswordVariable(DbEngine engine) => engine == DbEngine.Postgresql ? "PGPASSWORD" : "MYSQL_PWD";

    public static string DefaultUser(DbEngine engine) => engine == DbEngine.Postgresql ? "postgres" : "root";

    public static DatabaseTool DumpTool(DbEngine engine) => engine switch
    {
        DbEngine.Mariadb => DatabaseTool.MariaDbDump,
        DbEngine.Mysql => DatabaseTool.MySqlDump,
        _ => DatabaseTool.PgDump,
    };

    public static DatabaseTool ListTool(DbEngine engine) => engine switch
    {
        DbEngine.Mariadb => DatabaseTool.MariaDb,
        DbEngine.Mysql => DatabaseTool.MySql,
        _ => DatabaseTool.Psql,
    };

    /// <summary>The clients the target needs on the host (none in a container: the image has them).</summary>
    public static IEnumerable<DatabaseTool> HostTools(DatabaseTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Mode == DbAccessMode.DockerContainer)
        {
            yield break;
        }

        yield return DumpTool(target.Engine);
        if (target.Databases.Count == 0)
        {
            yield return ListTool(target.Engine);
        }

        if (target.Engine == DbEngine.Postgresql)
        {
            yield return DatabaseTool.PgDumpAll;
        }
    }

    /// <summary>The dump of one database: MariaDB / MySQL in SQL, PostgreSQL in custom format (<c>-Fc</c>, selective restore).</summary>
    public static IReadOnlyList<string> DumpArguments(DatabaseTarget target, DatabaseCredentials credentials, string database)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credentials);
        if (target.Engine == DbEngine.Postgresql)
        {
            return [.. PostgresConnection(target, credentials), "--format=custom", $"--dbname={database}"];
        }

        List<string> arguments = [.. MySqlConnection(target, credentials), "--single-transaction", "--routines", "--triggers", "--events", "--no-tablespaces"];
        if (target.Engine == DbEngine.Mysql)
        {
            // A dump restored on another server must not try to rewrite its GTID history.
            arguments.Add("--set-gtid-purged=OFF");
        }

        arguments.Add(database);
        return arguments;
    }

    /// <summary>The PostgreSQL roles and tablespaces, without the passwords when <paramref name="withoutPasswords"/> (a user that cannot read them).</summary>
    public static IReadOnlyList<string> GlobalsArguments(DatabaseTarget target, DatabaseCredentials credentials, bool withoutPasswords)
    {
        ArgumentNullException.ThrowIfNull(target);
        List<string> arguments = [.. PostgresConnection(target, credentials), "--globals-only"];
        if (withoutPasswords)
        {
            arguments.Add("--no-role-passwords");
        }

        return arguments;
    }

    /// <summary>The fixed query listing the databases, one name per line.</summary>
    public static IReadOnlyList<string> ListArguments(DatabaseTarget target, DatabaseCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Engine == DbEngine.Postgresql
            ? [.. PostgresConnection(target, credentials), "--dbname=postgres", "--no-psqlrc", "--no-align", "--tuples-only", $"--command={PostgresListQuery}"]
            : [.. MySqlConnection(target, credentials), "--batch", "--skip-column-names", "--execute=SHOW DATABASES"];
    }

    /// <summary>
    /// The listed names to dump: system databases left out, and names outside <see cref="DatabaseTarget.IsDatabaseName"/>
    /// counted in <paramref name="skipped"/> (they could not be passed safely).
    /// </summary>
    public static IReadOnlyList<string> SelectListed(DbEngine engine, IEnumerable<string> lines, out int skipped)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var names = new List<string>();
        skipped = 0;
        foreach (var name in lines.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal))
        {
            if (engine != DbEngine.Postgresql && MySqlSystemDatabases.Contains(name))
            {
                continue;
            }

            if (DatabaseTarget.IsDatabaseName(name))
            {
                names.Add(name);
            }
            else
            {
                skipped++;
            }
        }

        return names;
    }

    /// <summary>
    /// The command for a client: <c>docker exec [--env VARIABLE] &lt;id&gt; &lt;client&gt; ...</c> in a container,
    /// otherwise the client on the host. The password goes in <see cref="DatabaseCommand.Environment"/> only.
    /// </summary>
    /// <param name="executable">The docker CLI in a container, the client on the host otherwise.</param>
    /// <param name="readsInput">The client reads the standard input (a restore, 06b): <c>docker exec --interactive</c> passes it on.</param>
    public static DatabaseCommand Command(DatabaseTarget target, DatabaseTool tool, IReadOnlyList<string> toolArguments, string? password, string executable, bool readsInput = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(toolArguments);
        var variable = PasswordVariable(target.Engine);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (password is not null)
        {
            environment[variable] = password;
        }

        if (target.Mode != DbAccessMode.DockerContainer)
        {
            if (target.Engine == DbEngine.Postgresql)
            {
                environment["PGCONNECT_TIMEOUT"] = "30";
            }

            return new DatabaseCommand(executable, toolArguments, environment);
        }

        // Without a value, --env takes the variable from docker's own environment: the password is never an argument.
        List<string> arguments = ["exec"];
        if (readsInput)
        {
            arguments.Add("--interactive");
        }

        if (password is not null)
        {
            arguments.AddRange(["--env", variable]);
        }

        arguments.Add(target.ContainerId!);
        arguments.Add(DatabaseTools.Name(tool));
        arguments.AddRange(toolArguments);
        return new DatabaseCommand(executable, arguments, environment);
    }

    /// <summary>The file name of the dump in the snapshot: <c>&lt;engine&gt;/&lt;instance&gt;/&lt;base&gt;.sql</c> (<c>.dump</c> for PostgreSQL's custom format).</summary>
    public static string FileName(DatabaseTarget target, string database)
    {
        ArgumentNullException.ThrowIfNull(target);
        var extension = target.Engine == DbEngine.Postgresql && database != GlobalsName ? "dump" : "sql";
        return $"{target.EngineName}/{target.InstanceId:D}/{database}.{extension}";
    }

    /// <summary>The tag naming the database of the snapshot: <c>bh-db:&lt;instance&gt;/&lt;base&gt;</c>.</summary>
    public static string DatabaseTag(Guid instanceId, string database) => $"bh-db:{instanceId:D}/{database}";

    internal static List<string> MySqlConnection(DatabaseTarget target, DatabaseCredentials credentials)
    {
        List<string> arguments = [$"--user={credentials.User}"];
        switch (target.Mode)
        {
            case DbAccessMode.Remote:
                arguments.AddRange([$"--host={target.Host}", $"--port={Port(target, 3306)}", "--protocol=TCP"]);
                break;
            case DbAccessMode.Local when target.Port > 0:
                arguments.AddRange(["--host=127.0.0.1", $"--port={Port(target, 3306)}", "--protocol=TCP"]);
                break;
            default:
                // In a container, or locally without a port: the server's socket.
                break;
        }

        return arguments;
    }

    internal static List<string> PostgresConnection(DatabaseTarget target, DatabaseCredentials credentials)
    {
        List<string> arguments = [$"--username={credentials.User}", "--no-password"];
        switch (target.Mode)
        {
            case DbAccessMode.Remote:
                arguments.AddRange([$"--host={target.Host}", $"--port={Port(target, 5432)}"]);
                break;
            case DbAccessMode.Local when target.Port > 0:
                arguments.AddRange(["--host=127.0.0.1", $"--port={Port(target, 5432)}"]);
                break;
            case DbAccessMode.DockerContainer when target.Port > 0:
                // The socket of the container's server is named after its port.
                arguments.Add($"--port={Port(target, 5432)}");
                break;
            default:
                break;
        }

        return arguments;
    }

    private static string Port(DatabaseTarget target, int fallback) =>
        (target.Port > 0 ? target.Port : fallback).ToString(CultureInfo.InvariantCulture);
}
