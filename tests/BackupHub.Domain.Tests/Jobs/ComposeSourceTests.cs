using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

/// <summary>
/// Sub-step 06c: a Compose project source names a discovered project (F05, <c>.env</c> files included by default), and
/// the consistency mode names the project to stop with a bounded longest stop (F04).
/// </summary>
public sealed class ComposeSourceTests
{
    private static JobSource? Create(JobSourceInput input, out string error) => JobSource.TryCreate(input, windows: false, out error);

    [Fact]
    public void ASource_IncludesTheEnvFiles_ByDefault()
    {
        var source = Create(new JobSourceInput("compose", null, Project: "shop"), out var error);

        source.Should().Be(new ComposeProjectSource("shop", true), error);
        source!.Type.Should().Be("compose");
        Create(new JobSourceInput("compose", null, Project: "shop", IncludeEnvFiles: false), out _).Should().Be(new ComposeProjectSource("shop", false));
    }

    [Theory]
    [InlineData("; rm -rf /")]
    [InlineData("$(reboot)")]
    [InlineData("Shop")]
    [InlineData("-shop")]
    [InlineData("shop\"")]
    [InlineData("")]
    [InlineData(null)]
    public void AnInvalidProject_IsRefused_WithoutBeingEchoed(string? project)
    {
        Create(new JobSourceInput("compose", null, Project: project), out var error).Should().BeNull();

        if (!string.IsNullOrEmpty(project))
        {
            error.Should().NotContain(project);
        }
    }

    [Fact]
    public void AProject_AppearsInOneSourceOnly()
    {
        JobSettings.TryCreate(
            "job", true, [new JobSourceInput("compose", null, Project: "shop"), new JobSourceInput("compose", null, Project: "shop", IncludeEnvFiles: false)], [], false, out _, out var errors)
            .Should().BeFalse();

        errors["sources"].Should().ContainSingle().Which.Should().Contain("two sources");
    }

    [Fact]
    public void TheConsistencyMode_IsOffWhenAbsent_AndDefaultsToHalfAnHour()
    {
        DockerConsistency.TryCreate(null, out var none, out _).Should().BeTrue();
        none.Should().BeNull();

        DockerConsistency.TryCreate(new DockerConsistencyInput("shop", null), out var consistency, out _).Should().BeTrue();
        consistency!.Project.Should().Be("shop");
        consistency.MaxStopSeconds.Should().Be(1800);
    }

    [Theory]
    [InlineData("shop", 59, "dockerConsistency.maxStopSeconds")]
    [InlineData("shop", 21601, "dockerConsistency.maxStopSeconds")]
    [InlineData("x; docker rm -f", 600, "dockerConsistency.project")]
    [InlineData(null, 600, "dockerConsistency.project")]
    public void AnInvalidConsistencyMode_IsRefused(string? project, int seconds, string field)
    {
        DockerConsistency.TryCreate(new DockerConsistencyInput(project, seconds), out var consistency, out var errors).Should().BeFalse();

        consistency.Should().BeNull();
        errors.Should().ContainKey(field);
    }

    [Fact]
    public void AJob_KeepsItsConsistencyMode_AndLosesItWhenRemoved()
    {
        JobSettings.TryCreate("job", true, [new JobSourceInput("path", "/srv/shop")], [], false, out var settings, out _).Should().BeTrue();
        DockerConsistency.TryCreate(new DockerConsistencyInput("shop", 600), out var consistency, out _);
        var now = DateTimeOffset.UnixEpoch;

        var job = BackupJob.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), settings! with { DockerConsistency = consistency }, now);

        job.DockerConsistency.Should().Be(consistency);
        job.Update(settings!, now);
        job.DockerConsistency.Should().BeNull();
        job.ConsistencyMaxStopSeconds.Should().Be(0);
    }
}
