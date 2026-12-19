using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Connection;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Identity;
using BackupHub.Agent.Ipc;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Snapshots;
using BackupHub.Agent.Tools;
using BackupHub.Agent.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Hosting;

/// <summary>
/// The generic host of the agent. Its configuration is <c>agent.json</c> only: neither environment variables nor
/// arguments can widen roots or hooks (SECURITY.md S4).
/// </summary>
public static class AgentHost
{
    public static IHost Build(AgentCommandLine commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddJsonFile(Path.GetFullPath(commandLine.ConfigPath), optional: false, reloadOnChange: false);

        if (commandLine.Verb == AgentVerb.Run)
        {
            AddServiceIntegration(builder.Services);
        }

        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
        if (commandLine.Verb == AgentVerb.Run)
        {
            // After the service integration: the logs stay JSON under systemd too (journald keeps one line per entry).
            builder.Logging.AddJsonConsole();
        }
        else
        {
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        }

        AddAgentServices(builder.Services, builder.Configuration);
        builder.Services.AddSingleton(new AgentConfigPath(Path.GetFullPath(commandLine.ConfigPath)));
        if (commandLine.Verb == AgentVerb.Run)
        {
            AddRunServices(builder.Services);
        }
        else if (commandLine.Verb == AgentVerb.UpdateGuard)
        {
            AddUpdateGuardServices(builder.Services);
        }

        return builder.Build();
    }

    /// <summary>
    /// The service mode under systemd (<c>Type=notify</c>: ready once started, stopping on <c>SIGTERM</c>) or the
    /// Windows service control manager. Neither does anything when the agent runs in a console.
    /// </summary>
    public static void AddServiceIntegration(IServiceCollection services)
    {
        services.AddSystemd();
        services.AddWindowsService();
    }

    public static void AddAgentServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<AgentOptions>, AgentOptionsValidator>();
        services.AddOptions<AgentOptions>().Bind(configuration).ValidateOnStart();
        services.AddSingleton<AgentEnroller>();
    }

    /// <summary>The service mode: refuse to start without identity, then keep the <c>Connect</c> stream open.</summary>
    public static void AddRunServices(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AgentExitStatus>();
        services.AddSingleton(sp => new ConsoleAddress(sp.GetRequiredService<IOptions<AgentOptions>>().Value.ConsoleUrl));
        services.AddSingleton<ToolVersionDetector>();
        services.AddSingleton(sp => new ScheduleStore(sp.GetRequiredService<IOptions<AgentOptions>>().Value.DataDirectory));
        services.AddSingleton<ScheduleState>();
        services.AddSingleton(sp => new JobLocalState(
            sp.GetRequiredService<IOptions<AgentOptions>>().Value.DataDirectory, sp.GetRequiredService<ILogger<JobLocalState>>()));
        services.AddSingleton<CurrentJobSecretsClient>();
        services.AddSingleton(sp =>
        {
            var dataDirectory = sp.GetRequiredService<IOptions<AgentOptions>>().Value.DataDirectory;
            return new JobSecretCache(
                dataDirectory, ISecretSealer.ForThisMachine(dataDirectory), sp.GetRequiredService<ScheduleState>(), sp.GetRequiredService<ILogger<JobSecretCache>>());
        });
        services.AddSingleton<AgentHelloFactory>();
        services.AddSingleton<DiskUsageProbe>();
        services.AddSingleton<CertificateRenewer>();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
            return new PathGuard(settings.AllowedRoots, BrowsingExclusions.Default(settings.DataDirectory));
        });
        services.AddSingleton<DirectoryLister>();
        services.AddSingleton<DestinationTester>();
        services.AddSingleton<BackupExecutor>();
        services.AddSingleton<HookRunner>();
        services.AddSingleton<RepositoryStatsProbe>();
        services.AddSingleton<SnapshotReader>();
        services.AddSingleton(sp => new JobEventOutbox(
            new JobEventStore(sp.GetRequiredService<IOptions<AgentOptions>>().Value.DataDirectory),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<JobEventOutbox>>()));
        services.AddSingleton<RunCoordinator>();
        services.AddSingleton<IRunStarter>(sp => sp.GetRequiredService<RunCoordinator>());
        services.AddSingleton<IBackupCanceller>(sp => sp.GetRequiredService<RunCoordinator>());
        services.AddSingleton(sp => new CachingJobSecretsClient(
            sp.GetRequiredService<CurrentJobSecretsClient>(), sp.GetRequiredService<JobSecretCache>(), sp.GetRequiredService<ILogger<CachingJobSecretsClient>>()));
        services.AddSingleton(sp => new JobScheduler(
            sp.GetRequiredService<ScheduleState>(),
            sp.GetRequiredService<IRunStarter>(),
            sp.GetRequiredService<JobLocalState>(),
            sp.GetRequiredService<CachingJobSecretsClient>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<JobScheduler>>()));
        services.AddSingleton<DockerCli>();
        services.AddSingleton(sp => new DiscoveredContainers(
            sp.GetRequiredService<IOptions<AgentOptions>>().Value.DataDirectory, sp.GetRequiredService<ILogger<DiscoveredContainers>>()));
        services.AddSingleton<DockerDiscoverer>();
        services.AddSingleton<ComposeStopper>();
        services.AddSingleton<BackupHub.Agent.Databases.DatabaseTools>();
        services.AddSingleton<BackupHub.Agent.Databases.DatabaseDumper>();
        services.AddSingleton<BackupHub.Agent.Databases.DatabaseRestorer>();
        services.AddSingleton<BackupHub.Agent.Restores.FileRestorer>();
        services.AddSingleton<BackupHub.Agent.Maintenance.MaintenanceRunner>();
        services.TryAddSingleton<ISystemCommands, SystemCommands>();
        services.AddSingleton(_ => new UpdatePackageVerifier(UpdateTrustAnchor.FromAssembly(typeof(AgentHost).Assembly)));
        services.AddSingleton<UpdateEventOutbox>();
        services.AddSingleton(sp => new UpdateManager(
            sp.GetRequiredService<IOptions<AgentOptions>>(),
            sp.GetService<AgentConfigPath>() ?? new AgentConfigPath(Path.Combine(AppContext.BaseDirectory, "agent.json")),
            sp.GetRequiredService<RunCoordinator>(),
            sp.GetRequiredService<UpdateEventOutbox>(),
            UpdatePlatforms.Current(sp.GetRequiredService<ISystemCommands>()),
            sp.GetRequiredService<UpdatePackageVerifier>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<UpdateManager>>()));
        services.AddSingleton<CommandDispatcher>();
        services.AddHostedService<AgentIdentityGate>();
        services.AddHostedService<ResticVersionCheck>();
        // Before the scheduler: containers a killed agent left stopped run again before any new run (06c).
        services.AddHostedService<ComposeRecovery>();
        services.AddHostedService<BackupHub.Agent.Databases.DumpCopyCleanup>();
        services.AddHostedService<BackupHub.Agent.Maintenance.RestoreTestCleanup>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateManager>());
        services.AddHostedService<AgentConnectionService>();
        services.AddHostedService(sp => sp.GetRequiredService<JobScheduler>());
        AddLocalIpc(services);
        // Registered last, stopped first: the run in progress is cancelled while the stream can still carry CANCELLED.
        services.AddHostedService(sp => sp.GetRequiredService<RunCoordinator>());
    }

    /// <summary>The <c>update-guard</c> command (10b-2): the journal and the platform, nothing of the service.</summary>
    public static void AddUpdateGuardServices(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ISystemCommands, SystemCommands>();
        services.AddSingleton(sp => new UpdateGuard(
            new UpdateJournal(sp.GetRequiredService<IOptions<AgentOptions>>().Value.DataDirectory),
            UpdatePlatforms.Current(sp.GetRequiredService<ISystemCommands>())
                ?? throw new InvalidOperationException("Remote updates are not supported on this operating system."),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<UpdateGuard>>()));
    }

    /// <summary>
    /// The local channel of the tray client (09a). Only the Windows service listens: the pipe, its access rules and the
    /// caller's identity are Windows ones. The macOS agent will bring its own socket and identity check (phase 11).
    /// </summary>
    private static void AddLocalIpc(IServiceCollection services)
    {
        services.AddSingleton(sp => new IpcStatusProvider(
            sp.GetRequiredService<ScheduleState>(),
            sp.GetRequiredService<JobLocalState>(),
            sp.GetRequiredService<JobScheduler>().NextOccurrence,
            sp.GetRequiredService<JobEventOutbox>(),
            AgentInfoFactory.AgentVersion(),
            () => sp.GetRequiredService<ConsoleAddress>().Current));
        services.AddSingleton(sp => new IpcRequestHandler(
            sp.GetRequiredService<IOptions<AgentOptions>>(),
            sp.GetRequiredService<ScheduleState>(),
            sp.GetRequiredService<IRunStarter>(),
            sp.GetRequiredService<IBackupCanceller>(),
            sp.GetRequiredService<CachingJobSecretsClient>(),
            sp.GetRequiredService<IpcStatusProvider>(),
            sp.GetRequiredService<ILogger<IpcRequestHandler>>()));
        if (OperatingSystem.IsWindows())
        {
            AddWindowsPipe(services);
            services.AddSingleton<ICallerIdentityResolver, WindowsCallerIdentityResolver>();
            services.AddHostedService<LocalIpcServer>();
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AddWindowsPipe(IServiceCollection services) =>
        services.AddSingleton<IPipeServerFactory>(_ => new WindowsPipeServerFactory(IpcProtocol.PipeName(ServiceName.Current())));
}

/// <summary>The service refuses to start until the agent is enrolled.</summary>
public sealed partial class AgentIdentityGate(IOptions<AgentOptions> options, ILogger<AgentIdentityGate> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var identity = new AgentIdentityStore(options.Value.DataDirectory).Load()
            ?? throw new InvalidOperationException("The agent is not enrolled: run the enroll command first.");
        var notAfter = identity.Certificate.NotAfter.ToUniversalTime();
        LogReady(logger, identity.AgentId, notAfter);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} ready, certificate valid until {NotAfter:u}")]
    private static partial void LogReady(ILogger logger, Guid agentId, DateTime notAfter);
}

/// <summary>Exit code of the service mode, set by whatever stops the agent on purpose.</summary>
public sealed class AgentExitStatus
{
    public const int Success = 0;

    /// <summary>The server refuses the identity (revoked or unknown): restarting cannot help (systemd RestartPreventExitStatus).</summary>
    public const int IdentityRefused = 4;

    public int ExitCode { get; set; } = Success;
}
