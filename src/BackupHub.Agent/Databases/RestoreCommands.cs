using System.Text.RegularExpressions;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Databases;

/// <summary>
/// A <c>RestoreDatabase</c> request checked by the agent (06b, F22, SECURITY.md S9): ids, names and the snapshot keep the
/// forms below, the target passes the same rules as a database source. Nothing else from the server reaches a command.
/// </summary>
/// <param name="Snapshot"><see cref="RestoreCommands.Latest"/>, or a snapshot id (8 to 64 lowercase hexadecimal digits).</param>
public sealed record DatabaseRestoreRequest(
    Guid RestoreId,
    Guid JobId,
    Guid SourceInstanceId,
    string Database,
    string Snapshot,
    DatabaseTarget Target,
    string TargetDatabase,
    bool Overwrite)
{
    /// <summary>The target is the very database the snapshot was taken from.</summary>
    public bool IsSourceItself => Target.InstanceId == SourceInstanceId && string.Equals(TargetDatabase, Database, StringComparison.Ordinal);

    /// <summary>The dump's file in the snapshot: the engine is the target's, the server restores between instances of one engine.</summary>
    public string SourceFile => RestoreCommands.FileName(Target.Engine, SourceInstanceId, Database);

    /// <returns>Null with <paramref name="error"/> when anything does not fit: the restore is refused before any secret is asked.</returns>
    public static DatabaseRestoreRequest? TryCreate(RestoreDatabase message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!TryId(message.RestoreId, out var restoreId) || !TryId(message.JobId, out var jobId) || !TryId(message.SourceInstanceId, out var sourceId))
        {
            error = "The restore request has no valid restore, job or instance id.";
            return null;
        }

        if (message.Target is null)
        {
            error = "The restore request has no target instance.";
            return null;
        }

        var target = DatabaseTarget.TryCreate(message.Target, out var targetError);
        if (target is null)
        {
            error = targetError;
            return null;
        }

        error = DatabaseTarget.IsSavedWhole(target.Engine) ? "an engine it restores (Redis and SQLite are restored by hand)"
            : target.Databases.Count > 0 ? "a target without a list of databases"
            : !DatabaseTarget.IsDatabaseName(target.Engine, message.Database) ? "a valid source database name"
            : !DatabaseTarget.IsDatabaseName(target.Engine, message.TargetDatabase) ? "a valid target database name"
            : !RestoreCommands.IsSnapshot(message.Snapshot) ? "\"latest\" or a snapshot id"
            : string.Empty;
        if (error.Length > 0)
        {
            error = $"The restore request is refused by the agent: it needs {error}.";
            return null;
        }

        var request = new DatabaseRestoreRequest(restoreId, jobId, sourceId, message.Database, message.Snapshot, target, message.TargetDatabase, message.Overwrite);
        if (request.IsSourceItself && !request.Overwrite)
        {
            error = "The restore request targets the database the snapshot was taken from without the overwrite confirmation.";
            return null;
        }

        error = string.Empty;
        return request;
    }

    private static bool TryId(string text, out Guid id) => Guid.TryParse(text, out id) && id != Guid.Empty;
}

/// <summary>
/// The internal templates of a database restore, per engine (docs/DATABASES.md, « Restauration d'une base (F22) »):
/// <c>restic dump</c> of the snapshot's file streamed into <c>mariadb</c>, <c>mysql</c>, <c>pg_restore</c> or
/// <c>mongorestore</c>, after a fixed query that lists the target's databases and, when the target database is absent,
/// a fixed <c>CREATE DATABASE</c> (none for MongoDB: a database exists once it holds a collection). Every name is checked (<see cref="DatabaseTarget.IsDatabaseName"/>: no quote, no backtick),
/// the password only travels in the environment.
/// </summary>
public static partial class RestoreCommands
{
    public const string Latest = "latest";

    /// <summary><see cref="Latest"/> or a snapshot id: restic accepts a prefix of 8 characters or more.</summary>
    public static bool IsSnapshot(string? snapshot) =>
        string.Equals(snapshot, Latest, StringComparison.Ordinal) || (snapshot is not null && SnapshotId().IsMatch(snapshot));

    /// <summary>The client that reads the dump.</summary>
    public static DatabaseTool RestoreTool(DbEngine engine) => engine switch
    {
        DbEngine.Mariadb => DatabaseTool.MariaDb,
        DbEngine.Mysql => DatabaseTool.MySql,
        DbEngine.Mongodb => DatabaseTool.MongoRestore,
        _ => DatabaseTool.PgRestore,
    };

    /// <summary>The engine needs its target database created before the restore (not MongoDB).</summary>
    public static bool CreatesDatabase(DbEngine engine) => engine != DbEngine.Mongodb;

    /// <summary>The clients the restore needs on the host (none in a container): the listing and creation client, then the restore one.</summary>
    public static IEnumerable<DatabaseTool> HostTools(DatabaseTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Mode == DbAccessMode.DockerContainer)
        {
            return [];
        }

        return new[] { DumpCommands.ListTool(target.Engine), RestoreTool(target.Engine) }.Distinct();
    }

    /// <summary>The file of a database in its snapshot, as the backup named it (<see cref="DumpCommands.FileName"/>).</summary>
    public static string FileName(DbEngine engine, Guid instanceId, string database) =>
        DatabaseTarget.IsSavedWhole(engine)
            ? throw new ArgumentOutOfRangeException(nameof(engine), engine, "Not a restorable engine.")
            : DumpCommands.FileName(engine, instanceId, database);

    /// <summary>
    /// <c>restic dump</c> of the file: for <see cref="Latest"/>, the latest snapshot tagged <c>bh-db:&lt;source&gt;/&lt;base&gt;</c>;
    /// for an id, that snapshot (restic fails when it does not hold the file).
    /// </summary>
    public static List<string> ResticDumpArguments(DatabaseRestoreRequest request, string repository, string rclonePath)
    {
        ArgumentNullException.ThrowIfNull(request);
        List<string> arguments = ["-r", repository, "-o", $"rclone.program={rclonePath}", "dump"];
        if (request.Snapshot == Latest)
        {
            arguments.AddRange(["--tag", DumpCommands.DatabaseTag(request.SourceInstanceId, request.Database)]);
        }

        arguments.AddRange(["--", request.Snapshot, "/" + request.SourceFile]);
        return arguments;
    }

    /// <summary>A fixed <c>CREATE DATABASE</c> of a checked name, quoted for the engine.</summary>
    public static IReadOnlyList<string> CreateArguments(DatabaseTarget target, DatabaseCredentials credentials, string database)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credentials);
        if (!DatabaseTarget.IsDatabaseName(database))
        {
            throw new ArgumentException("Not a checked database name.", nameof(database));
        }

        return target.Engine == DbEngine.Postgresql
            ? [.. DumpCommands.PostgresConnection(target, credentials), "--dbname=postgres", "--no-psqlrc", "--set=ON_ERROR_STOP=1", $"--command=CREATE DATABASE \"{database}\""]
            : [.. DumpCommands.MySqlConnection(target, credentials), "--batch", $"--execute=CREATE DATABASE `{database}`"];
    }

    /// <summary>
    /// The client reading the dump on its standard input. MariaDB / MySQL: the SQL of one database (no <c>USE</c>, no
    /// <c>CREATE DATABASE</c> in it), each table dropped and recreated; the tables absent from the dump stay.
    /// PostgreSQL: <c>pg_restore</c> in one transaction, stopped at the first error, with <c>--clean --if-exists</c>
    /// over an existing database, and without owners nor privileges on another instance (its roles may not exist there).
    /// </summary>
    public static IReadOnlyList<string> RestoreArguments(DatabaseRestoreRequest request, DatabaseCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(credentials);
        var target = request.Target;
        if (target.Engine == DbEngine.Mongodb)
        {
            // The archive holds the source database alone: its namespaces are renamed to the target's. --drop drops each
            // collection of the archive before restoring it (the other collections of the target stay).
            List<string> mongo =
            [
                .. DumpCommands.MongoConnection(target, credentials), "--quiet", "--archive", "--stopOnError",
                $"--nsInclude={request.Database}.*", $"--nsFrom={request.Database}.*", $"--nsTo={request.TargetDatabase}.*",
            ];
            if (request.Overwrite)
            {
                mongo.Add("--drop");
            }

            return mongo;
        }

        if (target.Engine != DbEngine.Postgresql)
        {
            return [.. DumpCommands.MySqlConnection(target, credentials), "--binary-mode", $"--database={request.TargetDatabase}"];
        }

        List<string> arguments = [.. DumpCommands.PostgresConnection(target, credentials), $"--dbname={request.TargetDatabase}", "--single-transaction", "--exit-on-error"];
        if (request.Overwrite)
        {
            arguments.AddRange(["--clean", "--if-exists"]);
        }

        if (target.InstanceId != request.SourceInstanceId)
        {
            arguments.AddRange(["--no-owner", "--no-privileges"]);
        }

        return arguments;
    }

    [GeneratedRegex(@"\A[0-9a-f]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotId();
}
