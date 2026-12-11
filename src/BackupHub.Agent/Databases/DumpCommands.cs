using System.Globalization;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Databases;

/// <summary>A command the agent runs or hands to <c>restic --stdin-from-command</c>: started without a shell, each argument as is.</summary>
/// <param name="Environment">Variables added to the process: the password (<c>MYSQL_PWD</c>, <c>PGPASSWORD</c>, <c>REDISCLI_AUTH</c>), never in <paramref name="Arguments"/>.</param>
/// <param name="Input">
/// Written first on the standard input: the MongoDB tools read their password there (they read no variable, and
/// <c>--password</c> would be an argument). Such a command is run by the agent itself, never by <c>restic --stdin-from-command</c>.
/// </param>
public sealed record DatabaseCommand(string Executable, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string? Input = null)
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

    /// <summary>MongoDB databases never dumped by « all databases ».</summary>
    public static readonly IReadOnlySet<string> MongoSystemDatabases = new HashSet<string>(StringComparer.Ordinal) { "admin", "config", "local" };

    /// <summary>The fixed script listing the MongoDB databases, one name per line.</summary>
    public const string MongoListScript = "db.adminCommand({ listDatabases: 1, nameOnly: true }).databases.map(d => d.name).join('\\n')";

    /// <summary>The MongoDB users are authenticated against <c>admin</c> (the images' root user, and the usual place of a backup user).</summary>
    public const string MongoAuthenticationDatabase = "admin";

    /// <summary>Redis's user when none is named: <c>AUTH &lt;password&gt;</c> alone, as <c>requirepass</c> expects.</summary>
    public const string RedisDefaultUser = "default";

    /// <summary>The variable carrying the password to the client; null for MongoDB (its standard input) and SQLite (none).</summary>
    public static string? PasswordVariable(DbEngine engine) => engine switch
    {
        DbEngine.Postgresql => "PGPASSWORD",
        DbEngine.Mariadb or DbEngine.Mysql => "MYSQL_PWD",
        DbEngine.Redis => "REDISCLI_AUTH",
        _ => null,
    };

    /// <summary>The user when none is named: the engine's administrator.</summary>
    public static string DefaultUser(DbEngine engine) => engine switch
    {
        DbEngine.Postgresql => "postgres",
        DbEngine.Redis => RedisDefaultUser,
        DbEngine.Sqlite => string.Empty,
        _ => "root",
    };

    /// <summary>The engine's dump reads the password on its standard input (MongoDB).</summary>
    public static bool ReadsPasswordOnInput(DbEngine engine) => engine == DbEngine.Mongodb;

    public static DatabaseTool DumpTool(DbEngine engine) => engine switch
    {
        DbEngine.Mariadb => DatabaseTool.MariaDbDump,
        DbEngine.Mysql => DatabaseTool.MySqlDump,
        DbEngine.Mongodb => DatabaseTool.MongoDump,
        DbEngine.Redis => DatabaseTool.RedisCli,
        DbEngine.Sqlite => DatabaseTool.Sqlite3,
        _ => DatabaseTool.PgDump,
    };

    /// <summary>The client of the fixed listing query (and of <c>CREATE DATABASE</c> for a restore); none for an engine saved whole.</summary>
    public static DatabaseTool ListTool(DbEngine engine) => engine switch
    {
        DbEngine.Mariadb => DatabaseTool.MariaDb,
        DbEngine.Mysql => DatabaseTool.MySql,
        DbEngine.Mongodb => DatabaseTool.MongoShell,
        DbEngine.Postgresql => DatabaseTool.Psql,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Saved whole: never listed."),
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
        if (target.Databases.Count == 0 && !DatabaseTarget.IsSavedWhole(target.Engine))
        {
            yield return ListTool(target.Engine);
        }

        if (target.Engine == DbEngine.Postgresql)
        {
            yield return DatabaseTool.PgDumpAll;
        }
    }

    /// <summary>
    /// The dump of one database: MariaDB / MySQL in SQL, PostgreSQL in custom format (<c>-Fc</c>, selective restore),
    /// MongoDB as an archive on the standard output (no <c>--gzip</c>: restic deduplicates and compresses), Redis as
    /// its RDB file (<c>--rdb -</c>, the whole instance). Not SQLite: see <see cref="SqliteBackupArguments"/>.
    /// </summary>
    public static IReadOnlyList<string> DumpArguments(DatabaseTarget target, DatabaseCredentials credentials, string database)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credentials);
        switch (target.Engine)
        {
            case DbEngine.Postgresql:
                return [.. PostgresConnection(target, credentials), "--format=custom", $"--dbname={database}"];
            case DbEngine.Mongodb:
                return [.. MongoConnection(target, credentials), "--quiet", "--archive", $"--db={database}"];
            case DbEngine.Redis:
                return [.. RedisConnection(target, credentials), "--rdb", "-"];
            case DbEngine.Sqlite:
                throw new ArgumentException("A SQLite file is copied by SqliteBackupArguments.", nameof(target));
            default:
                break;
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

    /// <summary>
    /// The consistent copy of a SQLite file (06d): <c>sqlite3 -batch -bail &lt;file&gt; ".backup '&lt;copy&gt;'"</c>, the
    /// online backup API of SQLite, into a file of the agent (<paramref name="copy"/>, its own path, without a quote).
    /// </summary>
    public static IReadOnlyList<string> SqliteBackupArguments(DatabaseTarget target, string copy)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrEmpty(copy);
        if (target.Engine != DbEngine.Sqlite || target.FilePath is null)
        {
            throw new ArgumentException("Not a SQLite target.", nameof(target));
        }

        if (copy.Contains('\'', StringComparison.Ordinal) || copy.Any(char.IsControl))
        {
            // Inside single quotes sqlite3 takes the path as is: a quote would end it.
            throw new ArgumentException("The copy's path cannot be quoted for sqlite3.", nameof(copy));
        }

        return ["-batch", "-bail", target.FilePath, $".backup '{copy}'"];
    }

    /// <summary>The fixed query listing the databases, one name per line.</summary>
    public static IReadOnlyList<string> ListArguments(DatabaseTarget target, DatabaseCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Engine switch
        {
            DbEngine.Postgresql => [.. PostgresConnection(target, credentials), "--dbname=postgres", "--no-psqlrc", "--no-align", "--tuples-only", $"--command={PostgresListQuery}"],
            DbEngine.Mongodb => [.. MongoConnection(target, credentials), "--quiet", "--norc", "--eval", MongoListScript],
            _ => [.. MySqlConnection(target, credentials), "--batch", "--skip-column-names", "--execute=SHOW DATABASES"],
        };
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
            if ((engine is DbEngine.Mariadb or DbEngine.Mysql && MySqlSystemDatabases.Contains(name))
                || (engine == DbEngine.Mongodb && MongoSystemDatabases.Contains(name)))
            {
                continue;
            }

            if (DatabaseTarget.IsDatabaseName(engine, name))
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
    /// The command for a client: <c>docker exec [--interactive] [--env VARIABLE] &lt;id&gt; &lt;client&gt; ...</c> in a
    /// container, otherwise the client on the host. The password goes in <see cref="DatabaseCommand.Environment"/>, or
    /// for MongoDB in <see cref="DatabaseCommand.Input"/> (the client then reads its standard input); never an argument.
    /// </summary>
    /// <param name="executable">The docker CLI in a container, the client on the host otherwise.</param>
    /// <param name="readsInput">The client reads the standard input (a restore, 06b): <c>docker exec --interactive</c> passes it on.</param>
    public static DatabaseCommand Command(DatabaseTarget target, DatabaseTool tool, IReadOnlyList<string> toolArguments, string? password, string executable, bool readsInput = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(toolArguments);
        var variable = PasswordVariable(target.Engine);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        string? input = null;
        if (password is not null && variable is not null)
        {
            environment[variable] = password;
        }
        else if (password is not null && ReadsPasswordOnInput(target.Engine))
        {
            // mongodump, mongorestore and mongosh ask for it when --username has no --password, and read one line.
            input = password + "\n";
            readsInput = true;
        }

        if (target.Mode != DbAccessMode.DockerContainer)
        {
            if (target.Engine == DbEngine.Postgresql)
            {
                environment["PGCONNECT_TIMEOUT"] = "30";
            }

            return new DatabaseCommand(executable, toolArguments, environment, input);
        }

        // Without a value, --env takes the variable from docker's own environment: the password is never an argument.
        List<string> arguments = ["exec"];
        if (readsInput)
        {
            arguments.Add("--interactive");
        }

        if (environment.Count > 0)
        {
            arguments.AddRange(["--env", variable!]);
        }

        arguments.Add(target.ContainerId!);
        arguments.Add(DatabaseTools.Name(tool));
        arguments.AddRange(toolArguments);
        return new DatabaseCommand(executable, arguments, environment, input);
    }

    /// <summary>
    /// The file name of the dump in the snapshot: <c>&lt;engine&gt;/&lt;instance&gt;/&lt;base&gt;.&lt;extension&gt;</c>,
    /// <c>.sql</c> for MariaDB / MySQL and the PostgreSQL roles, <c>.dump</c> for PostgreSQL's custom format,
    /// <c>.archive</c> for MongoDB, <c>.rdb</c> for Redis, <c>.sqlite</c> for SQLite.
    /// </summary>
    public static string FileName(DatabaseTarget target, string database)
    {
        ArgumentNullException.ThrowIfNull(target);
        return FileName(target.Engine, target.InstanceId, database);
    }

    /// <inheritdoc cref="FileName(DatabaseTarget, string)"/>
    public static string FileName(DbEngine engine, Guid instanceId, string database)
    {
        var (name, extension) = engine switch
        {
            DbEngine.Mariadb => ("mariadb", "sql"),
            DbEngine.Mysql => ("mysql", "sql"),
            DbEngine.Postgresql => ("postgresql", database == GlobalsName ? "sql" : "dump"),
            DbEngine.Mongodb => ("mongodb", "archive"),
            DbEngine.Redis => ("redis", "rdb"),
            DbEngine.Sqlite => ("sqlite", "sqlite"),
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown engine."),
        };
        return $"{name}/{instanceId:D}/{database}.{extension}";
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

    /// <summary>
    /// MongoDB: in a container or locally without a port, the tools' default (<c>localhost:27017</c>); otherwise host
    /// and port. With a password only, the user authenticated against <see cref="MongoAuthenticationDatabase"/>.
    /// </summary>
    internal static List<string> MongoConnection(DatabaseTarget target, DatabaseCredentials credentials)
    {
        var arguments = new List<string>();
        switch (target.Mode)
        {
            case DbAccessMode.Remote:
                arguments.AddRange([$"--host={target.Host}", $"--port={Port(target, 27017)}"]);
                break;
            case DbAccessMode.Local or DbAccessMode.DockerContainer when target.Port > 0:
                arguments.AddRange(["--host=127.0.0.1", $"--port={Port(target, 27017)}"]);
                break;
            default:
                break;
        }

        if (credentials.Password is not null)
        {
            arguments.AddRange([$"--username={credentials.User}", $"--authenticationDatabase={MongoAuthenticationDatabase}"]);
        }

        return arguments;
    }

    /// <summary>
    /// Redis: <c>-h</c> and <c>-p</c> as for MongoDB (default <c>127.0.0.1:6379</c>), <c>--user</c> only for a named ACL
    /// user with a password; the password itself is <c>REDISCLI_AUTH</c>.
    /// </summary>
    internal static List<string> RedisConnection(DatabaseTarget target, DatabaseCredentials credentials)
    {
        var arguments = new List<string>();
        switch (target.Mode)
        {
            case DbAccessMode.Remote:
                arguments.AddRange(["-h", target.Host!, "-p", Port(target, 6379)]);
                break;
            case DbAccessMode.Local or DbAccessMode.DockerContainer when target.Port > 0:
                arguments.AddRange(["-h", "127.0.0.1", "-p", Port(target, 6379)]);
                break;
            default:
                break;
        }

        if (credentials.Password is not null && !string.Equals(credentials.User, RedisDefaultUser, StringComparison.Ordinal))
        {
            arguments.AddRange(["--user", credentials.User]);
        }

        return arguments;
    }

    private static string Port(DatabaseTarget target, int fallback) =>
        (target.Port > 0 ? target.Port : fallback).ToString(CultureInfo.InvariantCulture);
}
