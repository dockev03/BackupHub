using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

/// <summary>Sub-step 06a-3 (F01): a job's database source names an instance and, optionally, some of its databases.</summary>
public sealed class DatabaseSourceTests
{
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");

    private static JobSource? Create(JobSourceInput input, out string error) => JobSource.TryCreate(input, windows: false, out error);

    [Fact]
    public void ASource_KeepsItsDatabases_WithoutDuplicates()
    {
        var source = Create(new JobSourceInput("database", null, InstanceId, ["shop", "crm", "shop"]), out var error);

        source.Should().Be(new DatabaseSource(InstanceId, ["shop", "crm"]), error);
        source!.Type.Should().Be("database");
    }

    [Fact]
    public void NoDatabase_MeansAllOfThem()
    {
        var source = (DatabaseSource)Create(new JobSourceInput("database", null, InstanceId), out _)!;

        source.Databases.Should().BeEmpty();
    }

    [Fact]
    public void AnInstance_IsRequired()
    {
        Create(new JobSourceInput("database", null), out var missing).Should().BeNull();
        missing.Should().Contain("instanceId");
        Create(new JobSourceInput("database", null, Guid.Empty), out _).Should().BeNull();
    }

    [Theory]
    [InlineData("--all-databases")]
    [InlineData("_globals")]
    [InlineData("shop;drop table x")]
    [InlineData("a\nb")]
    [InlineData("")]
    [InlineData(null)]
    public void AnInvalidDatabaseName_IsRefused_WithoutBeingEchoed(string? name)
    {
        Create(new JobSourceInput("database", null, InstanceId, [name]), out var error).Should().BeNull();

        if (!string.IsNullOrEmpty(name))
        {
            error.Should().NotContain(name);
        }
    }

    [Fact]
    public void TooManyDatabases_AreRefused()
    {
        var names = Enumerable.Range(0, DatabaseSource.MaxDatabases + 1).Select(i => (string?)$"db{i}").ToArray();

        Create(new JobSourceInput("database", null, InstanceId, names), out _).Should().BeNull();
    }

    [Fact]
    public void AJob_UsesAnInstanceOnce_AndListsTheInstancesItUses()
    {
        var other = Guid.NewGuid();
        JobSettings.TryCreate("Db", true, [new JobSourceInput("database", null, InstanceId), new JobSourceInput("database", null, InstanceId, ["shop"])], [], false, out _, out var errors)
            .Should().BeFalse();
        errors.Should().ContainKey("sources");

        JobSettings.TryCreate("Db", true, [new JobSourceInput("path", "/srv"), new JobSourceInput("database", null, InstanceId), new JobSourceInput("database", null, other)], [], false, out var settings, out _)
            .Should().BeTrue();
        settings!.DatabaseInstanceIds.Should().BeEquivalentTo([InstanceId, other]);
    }
}
