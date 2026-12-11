using System.Text.RegularExpressions;

namespace BackupHub.Domain.Databases;

/// <summary>
/// The fields of a database instance as received. <c>Password</c> null keeps the stored one (none on creation),
/// <c>RemovePassword</c> drops it; a password is never returned.
/// </summary>
public sealed record DatabaseInstanceInput(
    string? Name,
    string? Engine,
    string? Mode,
    string? ContainerId = null,
    string? ComposeProject = null,
    string? Host = null,
    int? Port = null,
    string? Username = null,
    bool CredentialsFromContainer = false,
    string? Password = null,
    bool RemovePassword = false,
    string? FilePath = null);

/// <summary>
/// The editable part of an instance, validated (SECURITY.md S9): a trimmed name, a supported engine, the fields of its
/// mode only, and the forms of <see cref="DatabaseNames"/>. The password is not part of it: the use case encrypts it.
/// </summary>
public sealed partial record DatabaseInstanceSettings
{
    public const int NameMaxLength = 64;

    private DatabaseInstanceSettings()
    {
    }

    public string Name { get; private init; } = string.Empty;

    public DatabaseEngine Engine { get; private init; }

    public DatabaseAccessMode Mode { get; private init; }

    public string? ContainerId { get; private init; }

    public string? ComposeProject { get; private init; }

    public string? Host { get; private init; }

    public int? Port { get; private init; }

    public string? Username { get; private init; }

    public bool CredentialsFromContainer { get; private init; }

    /// <summary>For <see cref="DatabaseEngine.Sqlite"/>: the absolute path of the database file on the agent's host.</summary>
    public string? FilePath { get; private init; }

    /// <param name="hasStoredPassword">The instance has a password now (false on creation).</param>
    /// <param name="errors">Field name to messages, empty when valid.</param>
    public static bool TryCreate(DatabaseInstanceInput? input, bool hasStoredPassword, out DatabaseInstanceSettings? settings, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        settings = null;
        if (input is null)
        {
            errors["name"] = ["The instance is required."];
            return false;
        }

        var name = input.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > NameMaxLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Between 1 and {NameMaxLength} characters, without control characters."];
        }

        var engine = DatabaseNames.ParseEngine(input.Engine);
        if (engine is null)
        {
            errors["engine"] = [EngineList];
        }
        else if (!DatabaseNames.SupportedEngines.Contains(engine.Value))
        {
            errors["engine"] = [$"{input.Engine} is not supported yet: {EngineList}"];
        }

        var mode = DatabaseNames.ParseMode(input.Mode);
        if (mode is null)
        {
            errors["mode"] = ["dockerContainer, local or remote."];
        }

        var docker = mode == DatabaseAccessMode.DockerContainer;
        if (docker && (input.ContainerId is null || !ContainerIdForm().IsMatch(input.ContainerId)))
        {
            errors["containerId"] = ["The full id of a discovered container (64 lowercase hexadecimal characters)."];
        }
        else if (!docker && input.ContainerId is not null)
        {
            errors["containerId"] = ["Only for an instance in a container."];
        }

        if (input.ComposeProject is not null && (!docker || !ComposeProjectForm().IsMatch(input.ComposeProject)))
        {
            errors["composeProject"] = ["A Compose project name, only for an instance in a container."];
        }

        var remote = mode == DatabaseAccessMode.Remote;
        if (remote && !DatabaseNames.IsHost(input.Host))
        {
            errors["host"] = ["A host name or an IP address."];
        }
        else if (!remote && input.Host is not null)
        {
            errors["host"] = ["Only for a remote instance."];
        }

        if (input.Port is not null and (< 1 or > 65535))
        {
            errors["port"] = ["Between 1 and 65535."];
        }

        if (input.Username is not null && !DatabaseNames.IsUsername(input.Username))
        {
            errors["username"] = [$"Letters, digits, '_', '.', '@' or '-' ({DatabaseNames.MaxUsernameLength} characters at most), not starting with '-' or '.'."];
        }

        if (input.CredentialsFromContainer && !docker)
        {
            errors["credentialsFromContainer"] = ["Only for an instance in a container."];
        }

        if (input.Password is not null && !DatabaseNames.IsPassword(input.Password))
        {
            errors["password"] = [$"Between 1 and {DatabaseNames.MaxPasswordLength} characters."];
        }
        else if (input.Password is not null && input.CredentialsFromContainer)
        {
            errors["password"] = ["The credentials come from the container: no password is stored."];
        }
        else if (input.Password is not null && input.RemovePassword)
        {
            errors["password"] = ["Either a new password or its removal."];
        }

        var willHavePassword = input.Password is not null || (hasStoredPassword && !input.RemovePassword && !input.CredentialsFromContainer);
        // Redis has a password without a user (requirepass, the « default » user); the others need the user it belongs to.
        if (willHavePassword && input.Username is null && engine != DatabaseEngine.Redis && !errors.ContainsKey("password"))
        {
            errors["username"] = ["A stored password needs the user it belongs to."];
        }

        CheckSqlite(input, engine, mode, willHavePassword, errors);

        if (errors.Count > 0)
        {
            return false;
        }

        settings = new DatabaseInstanceSettings
        {
            Name = name,
            Engine = engine!.Value,
            Mode = mode!.Value,
            ContainerId = input.ContainerId,
            ComposeProject = input.ComposeProject,
            Host = input.Host,
            Port = input.Port,
            Username = input.Username,
            CredentialsFromContainer = input.CredentialsFromContainer,
            FilePath = input.FilePath,
        };
        return true;
    }

    private const string EngineList = "mariadb, mysql, postgresql, mongodb, redis or sqlite.";

    /// <summary>
    /// A SQLite instance is a file on the agent's host (06d): local mode, an absolute path, and nothing a server
    /// connection would need (no port, user nor password). The other engines have no file.
    /// </summary>
    private static void CheckSqlite(DatabaseInstanceInput input, DatabaseEngine? engine, DatabaseAccessMode? mode, bool willHavePassword, Dictionary<string, string[]> errors)
    {
        if (engine != DatabaseEngine.Sqlite)
        {
            if (input.FilePath is not null)
            {
                errors["filePath"] = ["Only for a SQLite instance."];
            }

            return;
        }

        if (mode is not null and not DatabaseAccessMode.Local)
        {
            errors["mode"] = ["A SQLite instance is a file on the agent's host: local mode only."];
        }

        if (!DatabaseNames.IsFilePath(input.FilePath))
        {
            errors["filePath"] = [$"The absolute path of the database file ({DatabaseNames.MaxFilePathLength} characters at most, no '.' or '..' segment)."];
        }

        if (input.Port is not null)
        {
            errors["port"] = ["Not for a SQLite instance."];
        }

        if (input.Username is not null)
        {
            errors["username"] = ["Not for a SQLite instance."];
        }

        if (willHavePassword && !errors.ContainsKey("password"))
        {
            errors["password"] = ["Not for a SQLite instance."];
        }
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerIdForm();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ComposeProjectForm();
}

/// <summary>
/// How an agent reaches a database engine (F01, DATA-MODEL.md). The password, when the server stores one, is encrypted
/// with the tenant's key and only leaves in <c>GetJobSecrets</c> (S5, S9); in « credentials from the container » mode
/// none is stored: the agent reads it in the container. <see cref="Revision"/> is part of the agent's schedule revision.
/// </summary>
public sealed class DatabaseInstance
{
    private DatabaseInstance()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public DatabaseEngine Engine { get; private set; }

    public DatabaseAccessMode Mode { get; private set; }

    /// <summary>Full id of the container, for <see cref="DatabaseAccessMode.DockerContainer"/>.</summary>
    public string? ContainerId { get; private set; }

    /// <summary>Compose project of the container, shown only.</summary>
    public string? ComposeProject { get; private set; }

    /// <summary>For <see cref="DatabaseAccessMode.Remote"/>.</summary>
    public string? Host { get; private set; }

    /// <summary>Null: the engine's default port (or the local socket).</summary>
    public int? Port { get; private set; }

    /// <summary>Null: read in the container, or the engine's administrator (<c>root</c>, <c>postgres</c>).</summary>
    public string? Username { get; private set; }

    /// <summary>The stored password, encrypted; null when there is none.</summary>
    public string? EncryptedPassword { get; private set; }

    public bool CredentialsFromContainer { get; private set; }

    /// <summary>For <see cref="DatabaseEngine.Sqlite"/>: the absolute path of the database file on the agent's host.</summary>
    public string? FilePath { get; private set; }

    public bool HasStoredPassword => EncryptedPassword is not null;

    /// <summary>Incremented by each change: the agent's schedule carries the instances its jobs use.</summary>
    public int Revision { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <param name="encryptedPassword">The new password, already encrypted; null for none.</param>
    public static DatabaseInstance Create(Guid id, Guid agentId, DatabaseInstanceSettings settings, string? encryptedPassword, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var instance = new DatabaseInstance
        {
            Id = id,
            AgentId = agentId,
            CreatedAt = now.ToUniversalTime(),
        };
        instance.Apply(settings, encryptedPassword, removePassword: false, now);
        instance.Revision = 1;
        return instance;
    }

    /// <param name="encryptedPassword">A new password, already encrypted; null keeps the stored one unless <paramref name="removePassword"/>.</param>
    public void Update(DatabaseInstanceSettings settings, string? encryptedPassword, bool removePassword, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Apply(settings, encryptedPassword, removePassword, now);
        Revision++;
    }

    private void Apply(DatabaseInstanceSettings settings, string? encryptedPassword, bool removePassword, DateTimeOffset now)
    {
        Name = settings.Name;
        Engine = settings.Engine;
        Mode = settings.Mode;
        ContainerId = settings.ContainerId;
        ComposeProject = settings.ComposeProject;
        Host = settings.Host;
        Port = settings.Port;
        Username = settings.Username;
        CredentialsFromContainer = settings.CredentialsFromContainer;
        FilePath = settings.FilePath;
        if (settings.CredentialsFromContainer || removePassword)
        {
            EncryptedPassword = null;
        }
        else if (encryptedPassword is not null)
        {
            EncryptedPassword = encryptedPassword;
        }

        UpdatedAt = now.ToUniversalTime();
    }
}
