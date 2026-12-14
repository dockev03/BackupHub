using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Text;
using WixToolset.Dtf.WindowsInstaller;

namespace BackupHub.Installer.CustomActions;

/// <summary>
/// Deferred custom actions of the MSI (09c), run as SYSTEM after the files and the service are installed.
///
/// <para><see cref="ConfigureAgent"/> writes the first agent.json (<c>agent init</c>, kept on an upgrade), enrolls the
/// agent when it has no identity yet and a token was given (<c>agent enroll --token-stdin</c>: the token reaches the
/// agent on its standard input, never in an argument), then starts the service once the agent is enrolled. The token
/// is never written to the MSI log nor to a file: the property is hidden and every line of the agent's output is
/// scrubbed of it before it is logged.</para>
///
/// <para><see cref="PurgeAgentData"/> deletes the configuration and the identity when the person asked for it
/// (REMOVE_DATA=1 or the box of the remove dialog), never during an upgrade (condition of the MSI).</para>
/// </summary>
public static class AgentSetupActions
{
    /// <summary>Separates the fields of CustomActionData: a character no Windows path, URL or token can contain.</summary>
    private const char Separator = '|';

    private static readonly char[] LineBreaks = { '\r', '\n' };

    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ServiceStartTimeout = TimeSpan.FromSeconds(30);

    [CustomAction]
    public static ActionResult ConfigureAgent(Session session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        // INSTALLFOLDER|DATAFOLDER|binary|service|SERVER_URL|CA_FINGERPRINT|ENROLL_TOKEN|failure message|ALLOWED_ROOTS...
        var fields = session["CustomActionData"].Split(Separator);
        if (fields.Length < 9)
        {
            session.Log("ConfigureAgent: unexpected custom action data.");
            return ActionResult.Failure;
        }

        var installFolder = fields[0];
        var dataFolder = fields[1];
        var agent = Path.Combine(installFolder, fields[2] + ".exe");
        var serviceName = fields[3];
        var server = fields[4].Trim();
        var fingerprint = fields[5].Trim();
        var token = fields[6].Trim();
        var failureMessage = fields[7];
        var roots = new List<string>();
        for (var index = 8; index < fields.Length; index++)
        {
            // The interactive dialog takes one folder per line; the command line separates them with '|'.
            foreach (var root in fields[index].Split(LineBreaks, StringSplitOptions.RemoveEmptyEntries))
            {
                if (root.Trim().Length > 0)
                {
                    roots.Add(root.Trim());
                }
            }
        }

        if (!ConfigureService(session, serviceName))
        {
            return Fail(session, failureMessage, "The recovery settings of the service could not be applied.");
        }

        var config = Path.Combine(dataFolder, "agent.json");
        var identity = Path.Combine(dataFolder, "data", "identity", "agent.crt");
        var createdConfig = false;

        if (!File.Exists(config))
        {
            if (server.Length == 0 || fingerprint.Length == 0)
            {
                return Fail(session, failureMessage, "SERVER_URL and CA_FINGERPRINT are required for a first installation.");
            }

            var arguments = new StringBuilder("init --config ").Append(Quote(config))
                .Append(" --server ").Append(Quote(server))
                .Append(" --ca-fingerprint ").Append(Quote(fingerprint));
            foreach (var root in roots)
            {
                arguments.Append(" --allowed-root ").Append(Quote(root));
            }

            var init = Run(session, agent, arguments.ToString(), standardInput: null, secret: null);
            if (init.ExitCode != 0)
            {
                return Fail(session, failureMessage, init.Errors);
            }

            createdConfig = true;
        }
        else if (server.Length > 0 || fingerprint.Length > 0 || roots.Count > 0)
        {
            session.Log("ConfigureAgent: agent.json already exists, kept as is (SERVER_URL, CA_FINGERPRINT and ALLOWED_ROOTS ignored).");
        }

        var enrolled = File.Exists(identity);
        if (!enrolled && token.Length > 0)
        {
            var enroll = Run(session, agent, "enroll --config " + Quote(config) + " --token-stdin", token, secret: token);
            token = string.Empty;
            if (enroll.ExitCode is 0 or 3)
            {
                enrolled = true;
            }
            else
            {
                if (createdConfig)
                {
                    // The installation is rolled back: a later attempt must not keep values that may be the cause.
                    TryDelete(session, config);
                }

                return Fail(session, failureMessage, enroll.Errors);
            }
        }
        else if (enrolled)
        {
            session.Log("ConfigureAgent: the agent is already enrolled (identity kept).");
        }
        else
        {
            session.Log("ConfigureAgent: no ENROLL_TOKEN, the agent is installed but not enrolled; the service is not started.");
        }

        if (enrolled)
        {
            StartService(session, serviceName);
        }

        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult PurgeAgentData(Session session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        var dataFolder = session["CustomActionData"].TrimEnd('\\');
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\');

        // Only a folder directly under ProgramData: a wrong value must never turn into a broad deletion.
        if (dataFolder.Length == 0
            || !string.Equals(Path.GetDirectoryName(dataFolder), programData, StringComparison.OrdinalIgnoreCase))
        {
            session.Log("PurgeAgentData: refused, the data folder is not directly under ProgramData.");
            return ActionResult.Success;
        }

        if (Directory.Exists(dataFolder))
        {
            try
            {
                Directory.Delete(dataFolder, recursive: true);
                session.Log("PurgeAgentData: configuration and data deleted.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The product is removed all the same: what is left can be deleted by hand.
                session.Log("PurgeAgentData: could not delete everything: " + e.Message);
            }
        }

        return ActionResult.Success;
    }

    /// <summary>
    /// Delayed automatic start and recovery: restart after 60 s (three times, counter reset after a day), non-zero
    /// exit codes counted as failures. Same settings as install.ps1.
    /// </summary>
    private static bool ConfigureService(Session session, string serviceName)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var sc = Path.Combine(system, "sc.exe");
        foreach (var arguments in new[]
        {
            "config " + Quote(serviceName) + " start= delayed-auto",
            "failure " + Quote(serviceName) + " reset= 86400 actions= restart/60000/restart/60000/restart/60000",
            "failureflag " + Quote(serviceName) + " 1",
        })
        {
            if (Run(session, sc, arguments, standardInput: null, secret: null).ExitCode != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static ActionResult Fail(Session session, string message, string details)
    {
        session.Log("ConfigureAgent: " + details);
        using (var record = new Record(1))
        {
            record[0] = "[1]";
            record[1] = message + Environment.NewLine + details;
            session.Message(InstallMessage.Error, record);
        }

        return ActionResult.Failure;
    }

    private static void StartService(Session session, string serviceName)
    {
        try
        {
            using var service = new ServiceController(serviceName);
            if (service.Status != ServiceControllerStatus.Running)
            {
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, ServiceStartTimeout);
            }

            session.Log("ConfigureAgent: service started.");
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
        {
            // The agent is installed and enrolled: the automatic start and the recovery actions take over.
            session.Log("ConfigureAgent: the service did not start now (" + e.Message + "); it starts with Windows.");
        }
    }

    private sealed class Outcome
    {
        public Outcome(int exitCode, string errors)
        {
            ExitCode = exitCode;
            Errors = errors;
        }

        public int ExitCode { get; }

        public string Errors { get; }
    }

    private static Outcome Run(Session session, string executable, string arguments, string? standardInput, string? secret)
    {
        var start = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable),
        };
        start.EnvironmentVariables.Remove("AGENT_ENROLL_TOKEN");

        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var errors = new StringBuilder();
        process.OutputDataReceived += (_, e) => Append(output, e.Data, secret);
        process.ErrorDataReceived += (_, e) => Append(errors, e.Data, secret);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (standardInput is not null)
        {
            process.StandardInput.WriteLine(standardInput);
        }

        process.StandardInput.Close();
        if (!process.WaitForExit((int)ProcessTimeout.TotalMilliseconds))
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
            }

            return new Outcome(-1, "The agent did not answer in time.");
        }

        process.WaitForExit();
        var verb = arguments.Split(' ')[0];
        session.Log("ConfigureAgent: " + Path.GetFileName(executable) + " " + verb + " exited with code " + process.ExitCode + ".");
        foreach (var line in output.ToString().Split('\n'))
        {
            if (line.Trim().Length > 0)
            {
                session.Log("  " + line.TrimEnd());
            }
        }

        var text = errors.ToString().Trim();
        return new Outcome(process.ExitCode, text.Length > 0 ? text : "Exit code " + process.ExitCode + ".");
    }

    /// <summary>Keeps a line of the agent's output, the token masked if it ever showed up in it.</summary>
    private static void Append(StringBuilder builder, string? line, string? secret)
    {
        if (line is null)
        {
            return;
        }

        lock (builder)
        {
            builder.AppendLine(string.IsNullOrEmpty(secret) ? line : line.Replace(secret, "***"));
        }
    }

    /// <summary>
    /// Quotes one argument for the command line of a Windows process: backslashes before a quote and at the end are
    /// doubled (a root such as D:\ would otherwise escape the closing quote). Windows paths, URLs and fingerprints
    /// never contain a quote; one would be refused by the agent anyway.
    /// </summary>
    private static string Quote(string value)
    {
        var builder = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in value)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            builder.Append('\\', c == '"' ? (backslashes * 2) + 1 : backslashes);
            backslashes = 0;
            builder.Append(c);
        }

        builder.Append('\\', backslashes * 2).Append('"');
        return builder.ToString();
    }

    private static void TryDelete(Session session, string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            session.Log("ConfigureAgent: could not delete " + path + ": " + e.Message);
        }
    }
}
