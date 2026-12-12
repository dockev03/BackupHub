using BackupHub.Agent.Maintenance;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Maintenance;

/// <summary>Sub-step 07b (F20, F23, F26): the agent checks every maintenance request and builds every restic argument itself.</summary>
public sealed class MaintenanceCommandsTests
{
    internal static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000071");
    private static readonly string Id = Guid.Parse("0193c6a4-0000-7000-8000-0000000000c1").ToString("D");
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);

    [Theory]
    [InlineData(0u, true)]
    [InlineData(5u, true)]
    [InlineData(100u, true)]
    [InlineData(101u, false)]
    public void ACheck_ReadsZeroTo100Percent(uint percent, bool valid)
    {
        var request = MaintenanceCommands.TryCreate(new CheckRepository { CheckId = Id, JobId = JobId.ToString("D"), ReadDataPercent = percent }, out _);

        (request is not null).Should().Be(valid);
    }

    [Theory]
    [InlineData("", "0193c6a4-0000-7000-8000-000000000071")]
    [InlineData("00000000-0000-0000-0000-000000000000", "0193c6a4-0000-7000-8000-000000000071")]
    [InlineData("0193c6a4-0000-7000-8000-0000000000c1", "--json")]
    public void InvalidIds_AreRefused(string checkId, string jobId)
    {
        MaintenanceCommands.TryCreate(new CheckRepository { CheckId = checkId, JobId = jobId }, out var error).Should().BeNull();
        error.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    [InlineData(100u, true)]
    [InlineData(101u, false)]
    public void ARestoreTest_DrawsOneTo100Files(uint size, bool valid)
    {
        (MaintenanceCommands.TryCreate(new VerifyRestore { TestId = Id, JobId = JobId.ToString("D"), SampleSize = size }, out _) is not null).Should().Be(valid);
    }

    [Fact]
    public void ADeletion_NamesDistinctFullIds_AndAMinimumAge()
    {
        ForgetSnapshots Message(uint days, params string[] ids)
        {
            var message = new ForgetSnapshots { DeletionId = Id, JobId = JobId.ToString("D"), MinimumAgeDays = days };
            message.SnapshotIds.AddRange(ids);
            return message;
        }

        MaintenanceCommands.TryCreate(Message(7, A, B), out _)!.SnapshotIds.Should().Equal(A, B);
        MaintenanceCommands.TryCreate(Message(7), out _).Should().BeNull();
        MaintenanceCommands.TryCreate(Message(7, A, A), out _).Should().BeNull();
        MaintenanceCommands.TryCreate(Message(7, "0a1b2c3d"), out _).Should().BeNull("a prefix could match another snapshot");
        MaintenanceCommands.TryCreate(Message(7, "latest"), out _).Should().BeNull();
        MaintenanceCommands.TryCreate(Message(7, "--keep-last=0"), out _).Should().BeNull();
        MaintenanceCommands.TryCreate(Message(0, A), out _).Should().BeNull();
        MaintenanceCommands.TryCreate(Message(366, A), out _).Should().BeNull();
    }

    [Fact]
    public void TheArguments_AreBuiltFromCheckedValues()
    {
        MaintenanceCommands.CheckArguments(0).Should().Equal("check");
        MaintenanceCommands.CheckArguments(5).Should().Equal("check", "--read-data-subset=5%");
        MaintenanceCommands.LatestSnapshotsArguments(JobId).Should().Equal("--no-lock", "snapshots", "--tag", $"bh-job:{JobId}", "--group-by", "tags", "--latest", "1");
        MaintenanceCommands.LsAllArguments(A).Should().Equal("--no-lock", "ls", "--", A);
        MaintenanceCommands.VerifyRestoreArguments(A, ["/srv/a", "/srv/b"], "/data/verify/x/aaaaaaaa")
            .Should().Equal("restore", "--verify", "--target", "/data/verify/x/aaaaaaaa", "--include", "/srv/a", "--include", "/srv/b", "--", A);
        MaintenanceCommands.ForgetArguments([A, B]).Should().Equal("forget", "--", A, B);
        MaintenanceCommands.PruneArguments().Should().Equal("prune");
    }

    [Fact]
    public void TheCheckSummary_IsRead_OnAHealthyAndADamagedRepository()
    {
        var healthy = MaintenanceCommands.ParseCheck("""{"message_type":"summary","num_errors":0,"broken_packs":null,"suggest_repair_index":false,"suggest_prune":false}""");
        var damaged = MaintenanceCommands.ParseCheck($$"""
            {"message_type":"status"}
            {"message_type":"summary","num_errors":1,"broken_packs":["{{A}}","not-a-pack"],"suggest_repair_index":false,"suggest_prune":false}
            """);
        var none = MaintenanceCommands.ParseCheck("no json at all");

        healthy.Should().BeEquivalentTo(new CheckOutput(true, 0, []));
        damaged.SummaryRead.Should().BeTrue();
        damaged.ErrorCount.Should().Be(1);
        damaged.BrokenPacks.Should().Equal(A);
        none.SummaryRead.Should().BeFalse();
    }

    [Fact]
    public void TheErrorMessages_AreCleanedAndBounded()
    {
        var lines = string.Join('\n', Enumerable.Range(0, 30).Select(i => $$"""{"message_type":"error","message":"pack {{i}}\ncontains errors\n"}"""))
            + "\n" + """{"message_type":"exit_error","code":1,"message":"Fatal: repository contains errors"}""" + "\nplain line\n" + new string('x', 3000);

        var messages = MaintenanceCommands.ErrorMessages(lines);

        messages.Should().HaveCount(MaintenanceCommands.MaxErrors);
        messages[0].Should().Be("pack 0 contains errors");
        messages.Should().OnlyContain(m => !m.Any(char.IsControl));
        MaintenanceCommands.ErrorMessages(new string('y', 3000)).Single().Length.Should().Be(MaintenanceCommands.MaxErrorLength);
    }

    [Fact]
    public void TheLatestSnapshots_AreReadPerGroup_OnlyTheJobs_NewestFirst()
    {
        var output = $$"""
            [{"group_key":{"hostname":"","paths":null,"tags":["bh-job:{{JobId}}"]},"snapshots":[{"time":"2026-12-10T10:00:00Z","tree":"t","paths":["/srv"],"hostname":"h","tags":["bh-job:{{JobId}}"],"id":"{{A}}"}]},
             {"group_key":{"hostname":"","paths":null,"tags":["bh-db:x/y","bh-job:{{JobId}}"]},"snapshots":[{"time":"2026-12-11T10:00:00Z","tree":"t","paths":["/x"],"hostname":"h","tags":["bh-db:x/y","bh-job:{{JobId}}"],"id":"{{B}}"}]},
             {"group_key":{},"snapshots":[{"time":"2026-12-12T10:00:00Z","tree":"t","paths":["/x"],"hostname":"h","tags":["bh-job:other"],"id":"{{new string('c', 64)}}"}]}]
            """;

        MaintenanceCommands.ParseLatestSnapshots(output, JobId).Select(s => s.Id).Should().Equal(B, A);
        MaintenanceCommands.ParseLatestSnapshots("not json", JobId).Should().BeEmpty();
    }

    [Fact]
    public void AFile_IsDrawable_OnlyWhenRestoredAsItself_AndNotTooBig()
    {
        static string Node(string path, string type = "file", long size = 6) =>
            $$"""{"name":"x","type":"{{type}}","path":"{{path}}","size":{{size}},"mtime":"2026-12-12T13:16:26.891820594Z","message_type":"node","struct_type":"node"}""";

        var file = MaintenanceCommands.ParseFile(A, Node("/srv/b.txt"));
        file.Should().NotBeNull();
        file!.Size.Should().Be(6);
        file.Modified.Should().Be(new DateTimeOffset(2026, 12, 12, 13, 16, 26, TimeSpan.Zero).AddTicks(8_918_205));
        MaintenanceCommands.ParseFile(A, Node("/srv", "dir")).Should().BeNull();
        MaintenanceCommands.ParseFile(A, Node("/srv/a*.txt")).Should().BeNull("restic would read it as a pattern");
        MaintenanceCommands.ParseFile(A, Node("/srv/big", size: MaintenanceCommands.MaxSampleFileBytes + 1)).Should().BeNull();
        MaintenanceCommands.ParseFile(A, "{\"struct_type\":\"snapshot\"}").Should().BeNull();
    }

    [Theory]
    [InlineData("/C/Users/alice/a.txt", true, @"C:\Users\alice\a.txt")]
    [InlineData("/d/data", true, @"D:\data")]
    [InlineData("/srv/a.txt", false, "/srv/a.txt")]
    [InlineData("/mariadb/x/shop.sql", true, null)]
    public void ATreePath_IsReadAsALocalPath(string treePath, bool windows, string? expected)
    {
        MaintenanceCommands.NativePath(treePath, windows).Should().Be(expected);
    }
}
