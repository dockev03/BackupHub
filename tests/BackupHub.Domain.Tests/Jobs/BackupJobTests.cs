using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class BackupJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    private static JobSettings Settings(string name = "Documents", bool enabled = true, string[]? sources = null, string[]? excludes = null)
    {
        JobSettings.TryCreate(name, enabled, TestSources.Paths(sources ?? ["/srv/docs"]), excludes ?? [], windows: false, out var settings, out var errors)
            .Should().BeTrue(string.Join(", ", errors.Keys));
        return settings!;
    }

    [Fact]
    public void Bandwidth_DefaultsToUnlimited_AndFollowsEachUpdate()
    {
        var job = BackupJob.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Settings(), Now);
        job.Bandwidth.Should().BeNull();

        BandwidthLimit.TryCreate(new BandwidthLimitInput(1024, null, null), out var limit, out _).Should().BeTrue();
        job.Update(Settings() with { Bandwidth = limit }, Now.AddMinutes(1));

        job.Bandwidth.Should().Be(limit);
        job.Revision.Should().Be(2);

        job.Update(Settings(), Now.AddMinutes(2));
        job.Bandwidth.Should().BeNull();
    }

    [Fact]
    public void Create_StartsAtRevisionOne_WithTheSettings()
    {
        var agentId = Guid.NewGuid();
        var destinationId = Guid.NewGuid();
        var job = BackupJob.Create(Guid.NewGuid(), agentId, destinationId, Settings(excludes: ["*.tmp"]), Now);

        job.AgentId.Should().Be(agentId);
        job.DestinationId.Should().Be(destinationId);
        job.Name.Should().Be("Documents");
        job.Enabled.Should().BeTrue();
        job.Sources.Should().Equal(new PathSource("/srv/docs"));
        job.Excludes.Should().Equal("*.tmp");
        job.Revision.Should().Be(1);
        job.CreatedAt.Should().Be(Now);
        job.UpdatedAt.Should().Be(Now);
    }

    [Fact]
    public void Update_IncrementsTheRevision()
    {
        var job = BackupJob.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Settings(), Now);

        job.Update(Settings("Photos", enabled: false, sources: ["/srv/photos", "/srv/videos"]), Now.AddMinutes(1));

        job.Name.Should().Be("Photos");
        job.Enabled.Should().BeFalse();
        job.Sources.Should().Equal(new PathSource("/srv/photos"), new PathSource("/srv/videos"));
        job.Revision.Should().Be(2);
        job.UpdatedAt.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void Settings_TrimTheName_AndDropDuplicates()
    {
        var settings = Settings("  Docs  ", sources: ["/srv/a", "/srv/a", "/srv/b"], excludes: ["*.tmp", "*.tmp"]);

        settings.Name.Should().Be("Docs");
        settings.Sources.Should().Equal(new PathSource("/srv/a"), new PathSource("/srv/b"));
        settings.Paths.Should().Equal("/srv/a", "/srv/b");
        settings.Excludes.Should().Equal("*.tmp");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\tb")]
    public void Settings_InvalidName_IsRefused(string name)
    {
        JobSettings.TryCreate(name, true, TestSources.Paths("/srv"), [], false, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("name");
    }

    [Fact]
    public void Settings_NameLongerThanTheLimit_IsRefused()
    {
        JobSettings.TryCreate(new string('a', JobSettings.NameMaxLength + 1), true, TestSources.Paths("/srv"), [], false, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("name");
    }

    [Fact]
    public void Settings_WithoutSources_AreRefused()
    {
        JobSettings.TryCreate("Docs", true, [], [], false, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("sources");
    }

    [Fact]
    public void Settings_WithTooManySources_AreRefused()
    {
        var sources = Enumerable.Range(0, JobSettings.MaxSources + 1).Select(i => $"/srv/{i}").ToArray();
        JobSettings.TryCreate("Docs", true, TestSources.Paths(sources), [], false, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("sources");
    }

    [Fact]
    public void Settings_WithTooManyExcludes_AreRefused()
    {
        var excludes = Enumerable.Range(0, JobSettings.MaxExcludes + 1).Select(i => $"*.{i}").ToArray();
        JobSettings.TryCreate("Docs", true, TestSources.Paths("/srv"), excludes, false, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("excludes");
    }

    [Fact]
    public void Settings_WithAnInvalidSourceOrExclude_AreRefused()
    {
        JobSettings.TryCreate("Docs", true, TestSources.Paths("/srv", "relative"), ["a\nb"], false, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKeys("sources", "excludes");
    }

    [Fact]
    public void Settings_FollowTheAgentPlatform()
    {
        JobSettings.TryCreate("Docs", true, TestSources.Paths("C:\\Data"), [], windows: true, out _, out _).Should().BeTrue();
        JobSettings.TryCreate("Docs", true, TestSources.Paths("C:\\Data"), [], windows: false, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("database")]
    [InlineData("Path")]
    [InlineData(null)]
    public void Settings_WithAnUnknownSourceType_AreRefused(string? type)
    {
        JobSettings.TryCreate("Docs", true, [new JobSourceInput(type, "/srv")], [], false, out _, out var errors).Should().BeFalse();

        errors["sources"].Should().ContainSingle().Which.Should().Contain("Unknown source type");
    }

    [Fact]
    public void Settings_WithANullSource_AreRefused()
    {
        JobSettings.TryCreate("Docs", true, [null], [], false, out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("sources");
    }
}
