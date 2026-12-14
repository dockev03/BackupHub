using System.Text.Json;
using System.Text.Json.Nodes;
using BackupHub.Agent.Hosting;
using BackupHub.Contracts;

namespace BackupHub.Agent.Configuration;

public enum AgentInitOutcome
{
    /// <summary>A new <c>agent.json</c> was written.</summary>
    Written,

    /// <summary><c>agent.json</c> already existed: kept as is (upgrade, repair, second run).</summary>
    Kept,

    /// <summary>A value is invalid: nothing was written.</summary>
    Invalid,
}

/// <summary>
/// Writes a first <c>agent.json</c> for the Windows installer (09c): server, CA fingerprint and browsable roots given
/// by the person who installs, folders derived from the location of the file (<c>&lt;folder&gt;/data</c> and
/// <c>&lt;folder&gt;/data/restore</c>, as the install scripts do). An existing file is never touched, so an upgrade
/// keeps the configuration. The result goes through <see cref="AgentOptionsValidator"/>: what init writes, the agent
/// starts with. No secret is ever written (the enrollment token goes to <c>enroll</c> on its standard input).
/// </summary>
public static class AgentConfigInitializer
{
    public static AgentInitOutcome Initialize(string configPath, AgentInitSettings settings, out IReadOnlyList<string> failures)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(settings);

        var path = Path.GetFullPath(configPath);
        if (File.Exists(path))
        {
            failures = [];
            return AgentInitOutcome.Kept;
        }

        var folder = Path.GetDirectoryName(path)!;
        var dataDirectory = Path.Combine(folder, "data");
        var restoreDirectory = Path.Combine(dataDirectory, "restore");
        var options = new AgentOptions
        {
            ServerUrl = Uri.TryCreate(settings.Server.Trim(), UriKind.Absolute, out var url) ? url : null,
            CaFingerprint = settings.CaFingerprint.Trim(),
            DataDirectory = dataDirectory,
            RestoreDirectory = restoreDirectory,
        };
        foreach (var root in settings.AllowedRoots)
        {
            options.AllowedRoots.Add(root);
        }

        var result = new AgentOptionsValidator().Validate(null, options);
        if (result.Failed)
        {
            failures = [.. result.Failures];
            return AgentInitOutcome.Invalid;
        }

        var fingerprint = Convert.ToHexStringLower(AgentChannelTrust.ParseFingerprint(options.CaFingerprint));
        var json = new JsonObject
        {
            ["serverUrl"] = url!.GetLeftPart(UriPartial.Authority),
            ["caFingerprint"] = fingerprint,
            ["dataDirectory"] = dataDirectory,
            ["allowedRoots"] = new JsonArray([.. options.AllowedRoots.Select(root => JsonValue.Create(root))]),
            ["restoreDirectory"] = restoreDirectory,
        };

        CreatePrivateDirectory(folder);
        CreatePrivateDirectory(dataDirectory);
        CreatePrivateDirectory(restoreDirectory);

        // Written next to the target then moved: a crash never leaves a half-written agent.json, which would be kept.
        var temporary = path + ".tmp";
        var fileOptions = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, fileOptions))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteTo(writer);
        }

        File.Move(temporary, path, overwrite: false);
        failures = [];
        return AgentInitOutcome.Written;
    }

    /// <summary>
    /// Creates a folder only the service account can read (Linux, macOS). On Windows the installer already restricts
    /// the parent folder (SYSTEM and Administrators) and the new folders inherit its ACL.
    /// </summary>
    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
