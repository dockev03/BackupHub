using BackupHub.Agent.Configuration;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Docker;

/// <summary>
/// Sub-step 06c with a real Docker daemon and a real restic (Linux CI): the containers of a project (label
/// <c>com.docker.compose.project</c>) are really stopped during the work and running again after it, also after a
/// failure; the <c>.env</c> files of a Compose folder are in its snapshot, or not, as the source asks.
/// </summary>
public sealed class RealComposeTests : IDisposable
{
    private const string RepositoryPassword = "real-compose-test-password";

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-real-compose-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string? ResticPath =>
        new[] { Environment.GetEnvironmentVariable("BACKUPHUB_TEST_RESTIC"), "/usr/local/bin/restic", "/usr/bin/restic" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void SkipUnlessDocker()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux containers.");
        Assert.SkipWhen(DockerCli.DefaultPaths.All(p => !File.Exists(p)), "The docker command line is not installed.");
    }

    /// <summary>A container of the project that stops at once on SIGTERM.</summary>
    private static IContainer ProjectContainer(string project) => new ContainerBuilder("alpine:3.21")
        .WithLabel("com.docker.compose.project", project)
        .WithCommand("sh", "-c", "trap 'exit 0' TERM; sleep 3600 & wait")
        .Build();

    private (ComposeStopper Stopper, DockerCli Cli) Stopper(string project)
    {
        var options = new AgentOptions { DataDirectory = Path.Combine(_directory, "data") };
        options.Docker.Enabled = true;
        options.Docker.AllowStopContainers = true;
        var wrapped = Options.Create(options);
        var registry = new DiscoveredContainers();
        registry.Replace([], [new DiscoveredProject(project, "/srv/" + project)]);
        var cli = new DockerCli(wrapped);
        return (new ComposeStopper(wrapped, cli, registry, NullLogger<ComposeStopper>.Instance), cli);
    }

    [Fact]
    public async Task TheProjectsContainers_AreStoppedDuringTheWork_AndRunAgainAfter_EvenOnFailure()
    {
        SkipUnlessDocker();
        var project = "bh06c-" + Guid.NewGuid().ToString("N")[..12];
        await using var first = ProjectContainer(project);
        await using var second = ProjectContainer(project);
        await using var other = ProjectContainer(project + "-other");
        await Task.WhenAll(first.StartAsync(Ct), second.StartAsync(Ct), other.StartAsync(Ct));
        var (stopper, cli) = Stopper(project);
        var expected = new[] { first.Id, second.Id }.Order(StringComparer.Ordinal).ToArray();
        (await cli.ProjectContainerIdsAsync(project, Ct)).Order(StringComparer.Ordinal).Should().Equal(expected);

        var phase = await stopper.RunStoppedAsync(project, TimeSpan.FromMinutes(2), async _ => await cli.ProjectContainerIdsAsync(project, Ct), Ct);

        phase.Result.Should().BeEmpty("no container of the project runs during the work");
        phase.Stopped.Should().Be(2);
        phase.RestartError.Should().BeNull();
        (await cli.ProjectContainerIdsAsync(project, Ct)).Order(StringComparer.Ordinal).Should().Equal(expected);
        (await cli.ProjectContainerIdsAsync(project + "-other", Ct)).Should().Equal(other.Id);

        var failing = () => stopper.RunStoppedAsync<int>(project, TimeSpan.FromMinutes(2), _ => throw new InvalidOperationException("backup failed"), Ct);

        await failing.Should().ThrowAsync<InvalidOperationException>();
        (await cli.ProjectContainerIdsAsync(project, Ct)).Order(StringComparer.Ordinal).Should().Equal(expected);
    }

    [Fact]
    public async Task TheEnvFiles_AreInTheComposeSnapshot_UnlessTheSourceLeavesThemOut()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A Linux restic.");
        Assert.SkipWhen(ResticPath is null, "restic is not installed (BACKUPHUB_TEST_RESTIC).");
        var folder = Path.Combine(_directory, "stacks", "shop");
        Directory.CreateDirectory(Path.Combine(folder, "config"));
        foreach (var file in new[] { "compose.yml", ".env", ".env.production", "config/.env", "config/app.env", "config/settings.yml" })
        {
            await File.WriteAllTextAsync(Path.Combine(folder, file), file, Ct);
        }

        var repository = Path.Combine(_directory, "repository");
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = RepositoryPassword,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        async Task<List<string>> Restic(params string[] arguments)
        {
            var lines = new List<string>();
            var result = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(ResticPath!, ["-r", repository, .. arguments], environment, TimeSpan.FromMinutes(2), lines.Add), Ct);
            result.ExitCode.Should().Be(0, result.StandardError);
            return lines;
        }

        await Restic("init");
        var request = new BackupRequest(Guid.NewGuid(), Guid.NewGuid(), [], []);
        var data = Path.Combine(_directory, "data");
        await Restic(BackupExecutor.ComposeBackupArguments(request, new ComposeTarget("shop", folder, IncludeEnvFiles: false), data).ToArray());
        var without = (await Restic("ls", "latest")).Select(l => l.Replace(folder, string.Empty, StringComparison.Ordinal)).ToList();
        await Restic(BackupExecutor.ComposeBackupArguments(request, new ComposeTarget("shop", folder, IncludeEnvFiles: true), data).ToArray());
        var with = (await Restic("ls", "latest")).Select(l => l.Replace(folder, string.Empty, StringComparison.Ordinal)).ToList();

        without.Should().Contain(["/compose.yml", "/config/app.env", "/config/settings.yml"]).And.NotContain(["/.env", "/.env.production", "/config/.env"]);
        with.Should().Contain(["/compose.yml", "/.env", "/.env.production", "/config/.env", "/config/app.env"]);
        (await Restic("snapshots", "--tag", "bh-compose:shop", "--json")).Should().ContainSingle().Which.Should().Contain("bh-compose:shop");
    }
}
