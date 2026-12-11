using System.Text;
using BackupHub.Agent.Snapshots;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Snapshots;

/// <summary>
/// Phase 07, sub-step 07a-1 (F21, F24): what the agent accepts from the server for the snapshot readings, the restic
/// arguments it builds, and how it reads restic's JSON.
/// </summary>
public sealed class SnapshotCommandsTests
{
    private const string JobId = "0193c6a4-0000-7000-8000-000000000071";
    private const string InstanceId = "0193c6a4-0000-7000-8000-0000000000db";
    private const string IdA = "d4e07ee9ab7b92da9a757e4f698e22736f5035f671480ff164b6b62a2fe65d14";
    private const string IdB = "95c47de62cba169ba548c302297453de2c9779148ccaff7b091b06a08a1ddfa0";

    [Theory]
    [InlineData("d4e07ee9", true)]
    [InlineData(IdA, true)]
    [InlineData("d4e07ee", false)]
    [InlineData("D4E07EE9", false)]
    [InlineData("latest", false)]
    [InlineData("d4e07ee9 --password", false)]
    [InlineData("", false)]
    public void SnapshotIds_AreHexadecimal(string value, bool accepted) => SnapshotCommands.IsSnapshotId(value).Should().Be(accepted);

    [Theory]
    [InlineData("/", true)]
    [InlineData("/srv/data", true)]
    [InlineData("/C/Users/me/Documents", true)]
    [InlineData("/srv/with space/[x]*", true)]
    [InlineData("", false)]
    [InlineData("srv", false)]
    [InlineData("/srv/", false)]
    [InlineData("//srv", false)]
    [InlineData("/srv//data", false)]
    [InlineData("/srv/./data", false)]
    [InlineData("/srv/../etc", false)]
    [InlineData("/srv/a\0b", false)]
    [InlineData("/srv/a\nb", false)]
    [InlineData("-/srv", false)]
    public void TreePaths_AreAbsoluteAndCanonical(string value, bool accepted) => SnapshotCommands.IsTreePath(value).Should().Be(accepted);

    [Fact]
    public void ALongTreePath_IsRefused() => SnapshotCommands.IsTreePath("/" + new string('a', 4096)).Should().BeFalse();

    [Fact]
    public void TheTags_AreBuiltByTheAgent()
    {
        Filter(new ListSnapshots { JobId = JobId })!.ResticTag.Should().Be($"bh-job:{JobId}");
        Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Paths })!.ResticTag.Should().Be($"bh-job:{JobId}");
        Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId, Database = "shop" })!
            .ResticTag.Should().Be($"bh-job:{JobId},bh-db:{InstanceId}/shop");
        Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId })!.ResticTag.Should().Be($"bh-job:{JobId}");
        Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId, Database = "_globals" }).Should().NotBeNull();
        Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Compose, Project = "web" })!.ResticTag.Should().Be($"bh-job:{JobId},bh-compose:web");
    }

    public static TheoryData<ListSnapshots> RefusedFilters() => new()
    {
        new ListSnapshots { JobId = "not-a-guid" },
        new ListSnapshots { JobId = JobId, Database = "shop" },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Paths, Project = "web" },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId, Database = "a,bh-job:other" },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId, Database = "a/b" },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId, Project = "web" },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Compose, Project = "Web,x" },
        new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Compose, InstanceId = InstanceId },
        new ListSnapshots { JobId = JobId, Kind = (SnapshotKind)42 },
    };

    [Theory]
    [MemberData(nameof(RefusedFilters))]
    public void AFilterOutOfRule_IsRefused(ListSnapshots message)
    {
        SnapshotCommands.TryCreateFilter(message, out var error).Should().BeNull();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void TheArguments_ReadWithoutALock_AndEndTheOptions()
    {
        SnapshotCommands.SnapshotsArguments(Filter(new ListSnapshots { JobId = JobId })!).Should().Equal("--no-lock", "snapshots", "--tag", $"bh-job:{JobId}");
        SnapshotCommands.LsArguments("d4e07ee9", "/srv").Should().Equal("--no-lock", "ls", "--", "d4e07ee9", "/srv");
        SnapshotCommands.DiffArguments("d4e07ee9", "95c47de6").Should().Equal("--no-lock", "diff", "--", "d4e07ee9", "95c47de6");
        SnapshotCommands.SnapshotsByIdArguments("d4e07ee9", "95c47de6").Should().Equal("--no-lock", "snapshots", "--", "d4e07ee9", "95c47de6");
    }

    [Fact]
    public void TheSnapshots_AreSortedNewestFirst_AndFiltered()
    {
        var output = $"[{Snapshot(IdA, "2026-12-10T08:00:00Z", $"bh-job:{JobId}")},{Snapshot(IdB, "2026-12-11T08:00:00Z", $"bh-job:{JobId}", $"bh-db:{InstanceId}/shop")}]";

        var all = SnapshotCommands.ParseSnapshots(output, Filter(new ListSnapshots { JobId = JobId }))!;
        all.Snapshots.Select(s => s.Id).Should().Equal(IdB, IdA);
        all.Truncated.Should().BeFalse();
        var first = all.Snapshots[1];
        first.TimeUnixMs.Should().Be(DateTimeOffset.Parse("2026-12-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds());
        first.Hostname.Should().Be("vm");
        first.Paths.Should().Equal("/srv/data");
        first.TotalFilesProcessed.Should().Be(2);
        first.TotalBytesProcessed.Should().Be(4);
        first.DataAddedBytes.Should().Be(1697);

        SnapshotCommands.ParseSnapshots(output, Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Paths }))!.Snapshots.Select(s => s.Id).Should().Equal(IdA);
        SnapshotCommands.ParseSnapshots(output, Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Database, InstanceId = InstanceId }))!
            .Snapshots.Select(s => s.Id).Should().Equal(IdB);
        SnapshotCommands.ParseSnapshots(output, Filter(new ListSnapshots { JobId = JobId, Kind = SnapshotKind.Compose }))!.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public void ASnapshotWithoutSummary_HasNoFigures()
    {
        var output = $$"""[{"time":"2026-12-10T08:00:00Z","paths":["/srv"],"hostname":"vm","tags":["bh-job:{{JobId}}"],"id":"{{IdA}}"}]""";

        var snapshot = SnapshotCommands.ParseSnapshots(output, null)!.Snapshots.Single();

        snapshot.HasTotalBytesProcessed.Should().BeFalse();
        snapshot.HasDataAddedBytes.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("not json")]
    public void AnUnreadableList_IsRefused(string output) => SnapshotCommands.ParseSnapshots(output, null).Should().BeNull();

    [Fact]
    public void ASnapshotWithoutAValidId_IsLeftOut()
    {
        var output = $"""[{Snapshot("d4e07ee9", "2026-12-10T08:00:00Z")},{Snapshot(IdB, "2026-12-11T08:00:00Z")}]""";

        SnapshotCommands.ParseSnapshots(output, null)!.Snapshots.Select(s => s.Id).Should().Equal(IdB);
    }

    [Fact]
    public void BeyondAThousandSnapshots_TheNewestAreKept()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var output = new StringBuilder("[");
        for (var i = 0; i < 1005; i++)
        {
            output.Append(i == 0 ? string.Empty : ",").Append(Snapshot(i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture), start.AddHours(i).ToString("O")));
        }

        var list = SnapshotCommands.ParseSnapshots(output.Append(']').ToString(), null)!;

        list.Truncated.Should().BeTrue();
        list.Snapshots.Should().HaveCount(SnapshotCommands.MaxSnapshots);
        list.Snapshots[0].Id.Should().Be(1004.ToString("x64", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheListStaysUnderItsBudget()
    {
        var longPaths = string.Join(',', Enumerable.Range(0, 64).Select(i => $"\"/{new string('p', 4000)}{i}\""));
        var output = "[" + string.Join(',', Enumerable.Range(0, 50).Select(i =>
            $$"""{"time":"2026-12-10T08:{{i:00}}:00Z","paths":[{{longPaths}}],"id":"{{i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture)}}"}""")) + "]";

        var list = SnapshotCommands.ParseSnapshots(output, null)!;

        list.Truncated.Should().BeTrue();
        list.CalculateSize().Should().BeLessThan(SnapshotCommands.ResultBudgetBytes);
    }

    [Fact]
    public void ANode_GivesMetadataOnly()
    {
        var node = SnapshotCommands.ParseNode("""{"name":"a.txt","type":"file","path":"/srv/a.txt","uid":0,"gid":0,"size":5,"mode":420,"mtime":"2026-12-11T16:49:15.420383985Z","message_type":"node","struct_type":"node"}""")!;

        node.Path.Should().Be("/srv/a.txt");
        node.Entry.Name.Should().Be("a.txt");
        node.Entry.Type.Should().Be(FsEntryType.File);
        node.Entry.SizeBytes.Should().Be(5);
        node.Entry.ModifiedUnixMs.Should().Be(DateTimeOffset.Parse("2026-12-11T16:49:15.420Z", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds());
        node.Entry.Readable.Should().BeTrue();

        SnapshotCommands.ParseNode("""{"name":"sub","type":"dir","path":"/srv/sub","size":99,"struct_type":"node"}""")!.Entry.Should()
            .Match<FsEntry>(e => e.Type == FsEntryType.Directory && e.SizeBytes == 0 && e.ModifiedUnixMs == 0);
        SnapshotCommands.ParseNode("""{"name":"l","type":"symlink","path":"/srv/l","struct_type":"node"}""")!.Entry.Type.Should().Be(FsEntryType.Symlink);
        SnapshotCommands.ParseNode("""{"name":"d","type":"dev","path":"/srv/d","struct_type":"node"}""")!.Entry.Type.Should().Be(FsEntryType.Other);
    }

    [Theory]
    [InlineData("""{"name":"a/b","type":"file","path":"/a/b","struct_type":"node"}""")]
    [InlineData("""{"name":"","type":"file","path":"/a","struct_type":"node"}""")]
    [InlineData("""{"name":"a","type":"file","struct_type":"node"}""")]
    [InlineData("""{"time":"2026-12-10T08:00:00Z","struct_type":"snapshot"}""")]
    [InlineData("""{"name":"a","type":"file","path":"/a""")]
    [InlineData("plain text")]
    public void AnUnusableNode_IsIgnored(string line) => SnapshotCommands.ParseNode(line).Should().BeNull();

    [Fact]
    public void TheParentOfATreePath()
    {
        SnapshotCommands.ParentOf("/").Should().BeNull();
        SnapshotCommands.ParentOf("/srv").Should().Be("/");
        SnapshotCommands.ParentOf("/srv/data/a.txt").Should().Be("/srv/data");
    }

    [Fact]
    public void TheDiff_KeepsTheChangesAndTheStatistics()
    {
        var diff = new SnapshotDiff();
        var size = 0;
        string[] lines =
        [
            """{"message_type":"change","path":"/src/a.txt","modifier":"M"}""",
            """{"message_type":"change","path":"/src/c.txt","modifier":"+"}""",
            """{"message_type":"change","path":"/src/newdir/","modifier":"+"}""",
            """{"message_type":"change","path":"/src/sub/b.txt","modifier":"-"}""",
            """{"message_type":"change","path":"/src/l","modifier":"T"}""",
            """{"message_type":"change","path":"/src/u","modifier":"U"}""",
            """{"message_type":"change","path":"/src/q","modifier":"?"}""",
            "not json",
        ];
        foreach (var line in lines)
        {
            SnapshotCommands.AddDiffLine(line, diff, ref size).Should().BeFalse();
        }

        SnapshotCommands.AddDiffLine(
            """{"message_type":"statistics","source_snapshot":"d4e07ee9","target_snapshot":"95c47de6","changed_files":1,"added":{"files":1,"dirs":1,"others":0,"data_blobs":2,"tree_blobs":3,"bytes":2043},"removed":{"files":1,"dirs":0,"others":2,"data_blobs":2,"tree_blobs":3,"bytes":1697}}""",
            diff,
            ref size).Should().BeTrue();

        diff.Changes.Select(c => (c.Path, c.Kind)).Should().Equal(
            ("/src/a.txt", SnapshotChangeKind.Modified),
            ("/src/c.txt", SnapshotChangeKind.Added),
            ("/src/newdir/", SnapshotChangeKind.Added),
            ("/src/sub/b.txt", SnapshotChangeKind.Removed),
            ("/src/l", SnapshotChangeKind.TypeChanged),
            ("/src/u", SnapshotChangeKind.Metadata));
        diff.Truncated.Should().BeFalse();
        (diff.ChangedFiles, diff.AddedFiles, diff.AddedDirs, diff.AddedOthers, diff.AddedBytes).Should().Be((1L, 1L, 1L, 0L, 2043L));
        (diff.RemovedFiles, diff.RemovedDirs, diff.RemovedOthers, diff.RemovedBytes).Should().Be((1L, 0L, 2L, 1697L));
    }

    [Fact]
    public void BeyondTenThousandChanges_TheDiffIsTruncated()
    {
        var diff = new SnapshotDiff();
        var size = 0;
        for (var i = 0; i < SnapshotCommands.MaxChanges + 5; i++)
        {
            SnapshotCommands.AddDiffLine($$"""{"message_type":"change","path":"/f{{i}}","modifier":"+"}""", diff, ref size);
        }

        diff.Changes.Should().HaveCount(SnapshotCommands.MaxChanges);
        diff.Truncated.Should().BeTrue();
    }

    [Fact]
    public void LongChangedPaths_StayUnderTheBudget()
    {
        var diff = new SnapshotDiff();
        var size = 0;
        for (var i = 0; i < 1000; i++)
        {
            SnapshotCommands.AddDiffLine($$"""{"message_type":"change","path":"/{{new string('p', 4000)}}{{i}}","modifier":"+"}""", diff, ref size);
        }

        diff.Truncated.Should().BeTrue();
        diff.CalculateSize().Should().BeLessThan(SnapshotCommands.ResultBudgetBytes);
    }

    [Fact]
    public void ResticErrors_AreRecognized()
    {
        SnapshotCommands.IsSnapshotMissing("""{"message_type":"exit_error","code":1,"message":"no matching ID found for prefix \"deadbeef\""}""").Should().BeTrue();
        SnapshotCommands.IsSnapshotMissing("Fatal: wrong password").Should().BeFalse();
        SnapshotCommands.IsSnapshotAmbiguous("Fatal: multiple IDs with prefix \"d4\" found").Should().BeTrue();
    }

    private static SnapshotFilter? Filter(ListSnapshots message) => SnapshotCommands.TryCreateFilter(message, out _);

    private static string Snapshot(string id, string time, params string[] tags) =>
        $$"""{"time":"{{time}}","tree":"74a8","paths":["/srv/data"],"hostname":"vm","username":"root","tags":[{{string.Join(',', tags.Select(t => $"\"{t}\""))}}],"program_version":"restic 0.20.0","summary":{"files_new":2,"data_added":1697,"total_files_processed":2,"total_bytes_processed":4},"id":"{{id}}","short_id":"{{id[..8]}}"}""";
}
