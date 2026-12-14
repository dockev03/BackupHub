namespace BackupHub.Agent.Configuration;

/// <summary>
/// The local configuration of the agent (<c>agent.json</c>, docs/DEPLOYMENT.md). The server can neither read nor
/// change it: browsable roots, hooks and the Docker integration are decided on the machine (SECURITY.md S4, S10).
/// </summary>
public sealed class AgentOptions
{
    /// <summary>Address of the agents channel, for example <c>https://192.168.1.10:9443</c>.</summary>
    public Uri? ServerUrl { get; set; }

    /// <summary>SHA-256 of the internal CA, given with the enrollment token (hex, with or without colons).</summary>
    public string CaFingerprint { get; set; } = string.Empty;

    /// <summary>Folder of the agent's own data (identity, cache). Absolute.</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>Folders the server may browse and back up. Absolute.</summary>
    public IList<string> AllowedRoots { get; } = new List<string>();

    /// <summary>Folder where restores land by default. Absolute when set.</summary>
    public string? RestoreDirectory { get; set; }

    /// <summary>Hooks a job may reference by name; the server never sends a command.</summary>
    public IDictionary<string, AgentHookOptions> Hooks { get; } = new Dictionary<string, AgentHookOptions>(StringComparer.Ordinal);

    /// <summary>Absolute path of <c>restic</c>; by default the file next to the agent executable. Never searched in PATH.</summary>
    public string? ResticPath { get; set; }

    /// <summary>Absolute path of <c>rclone</c>; by default the file next to the agent executable. Never searched in PATH.</summary>
    public string? RclonePath { get; set; }

    /// <summary>Docker integration, disabled by default (SECURITY.md S10).</summary>
    public AgentDockerOptions Docker { get; } = new();

    /// <summary>Clients of the database engines on the host, for the local and remote instances (06a-3).</summary>
    public AgentDatabaseOptions Databases { get; } = new();

    /// <summary>What the tray client of the machine may ask of the agent (09a). It can never change this file.</summary>
    public AgentTrayOptions Tray { get; } = new();
}

/// <summary>Who may start or stop a backup from the tray client (<c>tray.allowRunNow</c>).</summary>
public enum TrayRunPolicy
{
    /// <summary>Members of the local Administrators group only (the default).</summary>
    Admins,

    /// <summary>Nobody: the tray only shows the status.</summary>
    None,

    /// <summary>Every local user who may open the pipe.</summary>
    Everyone,
}

/// <summary>Local settings of the tray client's channel (docs/WINDOWS-CLIENT.md).</summary>
public sealed class AgentTrayOptions
{
    /// <summary>Governs <c>RunJobNow</c> and <c>CancelRun</c>. The status is open to every local user.</summary>
    public TrayRunPolicy AllowRunNow { get; set; } = TrayRunPolicy.Admins;

    /// <summary>
    /// Absolute path of the folder or file the administrators' "open the logs" shows (<c>GetLogPath</c>). Optional: the
    /// agent writes no log file itself, so without it the request answers <c>NOT_AVAILABLE</c>.
    /// </summary>
    public string? LogPath { get; set; }
}

/// <summary>Local settings of the database dumps.</summary>
public sealed class AgentDatabaseOptions
{
    /// <summary>
    /// Absolute paths of the engines' clients, by name (<c>mariadb-dump</c>, <c>mariadb</c>, <c>mysqldump</c>,
    /// <c>mysql</c>, <c>pg_dump</c>, <c>pg_dumpall</c>, <c>psql</c>). A client not listed is looked for in a fixed list
    /// of usual places (<see cref="BackupHub.Agent.Databases.DatabaseTools"/>); never in PATH.
    /// </summary>
    public IDictionary<string, string> Tools { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>A hook declared locally.</summary>
public sealed class AgentHookOptions
{
    /// <summary>Absolute path of the executable, run without a shell.</summary>
    public string Command { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 600;
}

/// <summary>Local switches of the Docker integration.</summary>
public sealed class AgentDockerOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// Absolute path of the <c>docker</c> command line; by default the first of a fixed list of usual places
    /// (<see cref="Docker.DockerCli.DefaultPaths"/>). Never searched in PATH.
    /// </summary>
    public string? Path { get; set; }

    public bool AllowExec { get; set; }

    public bool AllowStopContainers { get; set; }
}
