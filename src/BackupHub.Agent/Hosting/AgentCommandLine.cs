namespace BackupHub.Agent.Hosting;

public enum AgentVerb
{
    /// <summary>The service: requires an enrolled agent.</summary>
    Run,

    /// <summary>One-shot enrolment, run by the installers.</summary>
    Enroll,

    /// <summary>Writes a first <c>agent.json</c> when there is none (the Windows installer, 09c). Takes no secret.</summary>
    Init,

    /// <summary>
    /// Started by the agent itself from the copy of its previous executable (10b-2): installs the checked update and
    /// rolls it back if the new version does not connect in time. Does nothing without an update in progress.
    /// </summary>
    UpdateGuard,
}

/// <summary>What <c>init</c> writes in a new <c>agent.json</c>; the folders derive from the path of the file.</summary>
public sealed record AgentInitSettings(string Server, string CaFingerprint, IReadOnlyList<string> AllowedRoots);

/// <summary>
/// The command line: <c>[run|enroll|init] --config &lt;agent.json&gt; [--token-stdin]</c>. The enrollment token comes
/// from <see cref="TokenEnvironmentVariable"/> or the standard input, never from an argument (other users can read
/// the arguments of a process).
/// </summary>
public sealed record AgentCommandLine(AgentVerb Verb, string ConfigPath, bool TokenFromStdin)
{
    /// <summary>The values of <c>init</c>; null for the other commands.</summary>
    public AgentInitSettings? Init { get; init; }

    public const string TokenEnvironmentVariable = "AGENT_ENROLL_TOKEN";

    public const string Usage = """
        Usage:
          agent [run] --config <agent.json>
          agent enroll --config <agent.json> [--token-stdin]
          agent init --config <agent.json> --server <https://host:port> --ca-fingerprint <sha256> [--allowed-root <dir>]...
          agent update-guard --config <agent.json>   (started by the agent during an update)

        The enrollment token is read from the AGENT_ENROLL_TOKEN environment variable,
        or from the standard input with --token-stdin. It is never passed as an argument.
        """;

    public static bool TryParse(IReadOnlyList<string> args, out AgentCommandLine? commandLine, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        commandLine = null;
        var verb = AgentVerb.Run;
        string? config = null;
        var tokenFromStdin = false;
        string? server = null;
        string? fingerprint = null;
        var roots = new List<string>();
        var index = 0;

        if (args.Count > 0 && !args[0].StartsWith('-'))
        {
            switch (args[0])
            {
                case "run":
                    verb = AgentVerb.Run;
                    break;
                case "enroll":
                    verb = AgentVerb.Enroll;
                    break;
                case "init":
                    verb = AgentVerb.Init;
                    break;
                case "update-guard":
                    verb = AgentVerb.UpdateGuard;
                    break;
                default:
                    error = $"Unknown command '{args[0]}'.";
                    return false;
            }

            index = 1;
        }

        for (; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--config" when index + 1 < args.Count && !string.IsNullOrWhiteSpace(args[index + 1]):
                    config = args[++index];
                    break;
                case "--config":
                    error = "--config needs the path of agent.json.";
                    return false;
                case "--token-stdin" when verb == AgentVerb.Enroll:
                    tokenFromStdin = true;
                    break;
                case "--server" or "--ca-fingerprint" or "--allowed-root" when verb != AgentVerb.Init:
                    error = $"{args[index]} is only accepted by init.";
                    return false;
                case "--server" or "--ca-fingerprint" or "--allowed-root" when index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]):
                    error = $"{args[index]} needs a value.";
                    return false;
                case "--server" when server is null:
                    server = args[++index];
                    break;
                case "--ca-fingerprint" when fingerprint is null:
                    fingerprint = args[++index];
                    break;
                case "--allowed-root":
                    roots.Add(args[++index]);
                    break;
                case var token when token == "--token" || token.StartsWith("--token=", StringComparison.Ordinal):
                    error = $"The enrollment token is never passed as an argument: use {TokenEnvironmentVariable} or --token-stdin.";
                    return false;
                default:
                    error = $"Unknown option '{args[index]}'.";
                    return false;
            }
        }

        if (config is null)
        {
            error = "--config is required.";
            return false;
        }

        if (verb == AgentVerb.Init && (server is null || fingerprint is null))
        {
            error = "init needs --server and --ca-fingerprint.";
            return false;
        }

        commandLine = new AgentCommandLine(verb, config, tokenFromStdin)
        {
            Init = verb == AgentVerb.Init ? new AgentInitSettings(server!, fingerprint!, roots) : null,
        };
        error = null;
        return true;
    }

    /// <summary>
    /// Reads the token from the standard input or the environment, then removes it from the environment so that
    /// child processes never inherit it. Null when there is none.
    /// </summary>
    public string? ReadToken(TextReader stdin)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        var token = TokenFromStdin ? stdin.ReadLine() : Environment.GetEnvironmentVariable(TokenEnvironmentVariable);
        Environment.SetEnvironmentVariable(TokenEnvironmentVariable, null);
        return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }
}
