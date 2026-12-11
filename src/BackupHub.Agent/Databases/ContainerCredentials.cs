using System.Text.Json;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Databases;

/// <summary>A user and its password, for one dump. Never logged, never sent to the server.</summary>
public sealed record DatabaseCredentials(string User, string? Password)
{
    public override string ToString() => $"DatabaseCredentials {{ User = {User}, *** }}";
}

/// <summary>
/// « Credentials from the container » (docs/DATABASES.md, SECURITY.md S9): at the time of the dump, the agent reads the
/// values of a closed list of variables of the container with a fixed <c>docker inspect</c> template, picks one
/// complete set, and passes the password to <c>docker exec -e MYSQL_PWD</c>, <c>-e PGPASSWORD</c> or
/// <c>-e REDISCLI_AUTH</c> through the environment of the docker process (MongoDB: on the tool's standard input). The value never leaves the machine and is never an argument. A set of user and
/// password comes first, then the administrator's; a user set on the instance picks the set of that user. Variables
/// ending in <c>_FILE</c> are not read (a file inside the container would need <c>docker exec cat</c>, S10).
/// </summary>
public static class ContainerCredentials
{
    private static readonly Dictionary<DbEngine, CredentialSet[]> Sets = new()
    {
        [DbEngine.Mariadb] =
        [
            new("MARIADB_USER", null, "MARIADB_PASSWORD"),
            new("MYSQL_USER", null, "MYSQL_PASSWORD"),
            new(null, "root", "MARIADB_ROOT_PASSWORD"),
            new(null, "root", "MYSQL_ROOT_PASSWORD"),
        ],
        [DbEngine.Mysql] =
        [
            new("MYSQL_USER", null, "MYSQL_PASSWORD"),
            new(null, "root", "MYSQL_ROOT_PASSWORD"),
        ],
        [DbEngine.Postgresql] =
        [
            // The official image: POSTGRES_USER is optional and defaults to postgres.
            new("POSTGRES_USER", "postgres", "POSTGRES_PASSWORD"),
            new("POSTGRESQL_USERNAME", null, "POSTGRESQL_PASSWORD"),
            new(null, "postgres", "POSTGRESQL_POSTGRES_PASSWORD"),
        ],
        [DbEngine.Mongodb] =
        [
            new("MONGO_INITDB_ROOT_USERNAME", null, "MONGO_INITDB_ROOT_PASSWORD"),
            // Bitnami: MONGODB_ROOT_USER is optional and defaults to root.
            new("MONGODB_ROOT_USER", "root", "MONGODB_ROOT_PASSWORD"),
        ],
        [DbEngine.Redis] =
        [
            // Bitnami: requirepass, the « default » user. The official image has no password unless its command sets one.
            new(null, DumpCommands.RedisDefaultUser, "REDIS_PASSWORD"),
        ],
    };

    /// <summary>The variables read for an engine: user and password names of its sets, nothing else.</summary>
    public static IReadOnlyList<string> VariableNames(DbEngine engine) =>
        Sets.TryGetValue(engine, out var sets)
            ? [.. sets.SelectMany(s => s.UserVariable is null ? [s.PasswordVariable] : new[] { s.UserVariable, s.PasswordVariable }).Distinct(StringComparer.Ordinal)]
            : [];

    /// <summary>
    /// The <c>docker inspect --format</c> template: each environment entry whose name is one of
    /// <see cref="VariableNames"/>, as a JSON string <c>"NAME=value"</c>, one per line. Built from constants only.
    /// </summary>
    public static string InspectFormat(DbEngine engine)
    {
        var names = string.Join(' ', VariableNames(engine).Select(name => $"\"{name}\""));
        return $"{{{{range .Config.Env}}}}{{{{if eq (index (split . \"=\") 0) {names}}}}}{{{{json .}}}}{{{{println}}}}{{{{end}}}}{{{{end}}}}";
    }

    /// <summary>Reads the lines printed by <see cref="InspectFormat"/>: only the expected names are kept.</summary>
    public static Dictionary<string, string> ParseVariables(DbEngine engine, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var expected = VariableNames(engine).ToHashSet(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            string? entry;
            try
            {
                entry = JsonSerializer.Deserialize<string>(line);
            }
            catch (JsonException)
            {
                continue;
            }

            var equals = entry?.IndexOf('=', StringComparison.Ordinal) ?? -1;
            if (equals <= 0)
            {
                continue;
            }

            var name = entry![..equals];
            if (expected.Contains(name))
            {
                values[name] = entry[(equals + 1)..];
            }
        }

        return values;
    }

    /// <summary>The credentials to use, or null with a message that names variables, never a value.</summary>
    /// <param name="wantedUser">The user set on the instance; null takes the first complete set.</param>
    public static DatabaseCredentials? Choose(DbEngine engine, IReadOnlyDictionary<string, string> values, string? wantedUser, out string error)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var set in Sets.GetValueOrDefault(engine) ?? [])
        {
            var user = set.UserVariable is not null && values.TryGetValue(set.UserVariable, out var named) && named.Length > 0 ? named : set.DefaultUser;
            if (user is null || !values.TryGetValue(set.PasswordVariable, out var password) || password.Length == 0)
            {
                continue;
            }

            if (wantedUser is not null && !string.Equals(user, wantedUser, StringComparison.Ordinal))
            {
                continue;
            }

            if (!DatabaseTarget.IsUsername(user) || !DatabaseTarget.IsPassword(password))
            {
                error = $"The container's {set.UserVariable ?? set.PasswordVariable} holds a user name or password the agent does not accept: store the credentials on the server.";
                return null;
            }

            error = string.Empty;
            return new DatabaseCredentials(user, password);
        }

        error = wantedUser is null
            ? "The container's environment holds no usable credentials (variables ending in _FILE are not read): store a user and password on the server."
            : $"The container's environment holds no password for user {wantedUser}: store the credentials on the server.";
        return null;
    }

    /// <param name="UserVariable">The variable naming the user; null: always <paramref name="DefaultUser"/>.</param>
    /// <param name="DefaultUser">The user when <paramref name="UserVariable"/> is absent; null: the set needs it.</param>
    private sealed record CredentialSet(string? UserVariable, string? DefaultUser, string PasswordVariable);
}
