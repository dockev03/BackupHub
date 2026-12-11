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
