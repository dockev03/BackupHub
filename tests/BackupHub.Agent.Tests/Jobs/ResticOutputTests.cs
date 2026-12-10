using BackupHub.Agent.Jobs;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 04, sub-step 04c-1: the JSON lines of <c>restic backup --json</c> (restic 0.20). Only <c>status</c> and
/// <c>summary</c> are read; nothing else, malformed or not, fails a run.
/// </summary>
public sealed class ResticOutputTests
{
    internal const string SnapshotId = "4b6f0d1c8e2a7f3b9c5d1e0f2a4b6c8d0e1f3a5b7c9d1e3f5a7b9c1d3e5f7a9b";

    internal const string StatusLine =
        """{"message_type":"status","seconds_elapsed":3,"seconds_remaining":7,"percent_done":0.3,"total_files":10,"files_done":3,"total_bytes":1000,"bytes_done":300,"error_count":1,"current_files":["/srv/data/secret-name.txt"]}""";

    internal const string SummaryLine =
        $$"""{"message_type":"summary","files_new":5,"files_changed":2,"files_unmodified":3,"dirs_new":1,"dirs_changed":0,"dirs_unmodified":2,"data_blobs":7,"tree_blobs":2,"data_added":4096,"data_added_packed":2048,"total_files_processed":10,"total_bytes_processed":1000,"total_duration":1.5,"backup_start":"2026-12-10T12:00:00Z","backup_end":"2026-12-10T12:00:01Z","snapshot_id":"{{SnapshotId}}"}""";

    [Fact]
    public void AStatusLine_GivesTheProgress()
    {
        ResticOutput.Parse(StatusLine).Should().Be(new ResticStatus(0.3, 3, 10, 300, 1000, 1, 3, 7));
    }

    [Fact]
    public void TheSummaryLine_GivesTheResult()
    {
        ResticOutput.Parse(SummaryLine).Should().Be(new ResticSummary(SnapshotId, 5, 2, 3, 4096, 10, 1000, 1.5));
    }

    [Theory]
    [InlineData("")]
    [InlineData("open repository")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"message_type":"verbose_status","action":"new","item":"/srv/a"}""")]
    [InlineData("""{"message_type":"error","error":{"message":"permission denied"},"during":"archival","item":"/srv/a"}""")]
    [InlineData("""{"message_type":42}""")]
    [InlineData("""{"percent_done":0.5}""")]
    public void AnythingElse_IsIgnored(string line)
    {
        ResticOutput.Parse(line).Should().BeNull();
    }

    [Fact]
    public void OddValues_AreBounded()
    {
        var status = ResticOutput.Parse("""{"message_type":"status","percent_done":7,"files_done":-4,"total_files":"x","bytes_done":1e30}""");
        var summary = ResticOutput.Parse("""{"message_type":"summary","snapshot_id":"../../etc","total_duration":-3}""");

        status.Should().Be(new ResticStatus(1, 0, 0, 0, 0, 0, 0, 0));
        summary.Should().Be(new ResticSummary(null, 0, 0, 0, 0, 0, 0, 0));
    }
}
