using BackupHub.Agent.Restores;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Restores;

/// <summary>Sub-step 07a-2 (F21, F25): what the agent accepts in <c>RestoreFiles</c>, and restic's arguments.</summary>
public sealed class FileRestoreCommandsTests
{
    internal static readonly Guid RestoreId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000f1");
    internal static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000071");

    internal static RestoreFiles Message(string snapshot = "0123abcd", params string[] paths)
    {
        var message = new RestoreFiles { RestoreId = RestoreId.ToString(), JobId = JobId.ToString(), SnapshotId = snapshot };
        message.Paths.Add(paths);
        return message;
    }

    [Fact]
    public void AValidRequest_KeepsItsPaths_WithoutDuplicates()
    {
        var request = FileRestoreCommands.TryCreate(Message("0123abcd", "/home/a", "/C/Users/b c", "/home/a"), out var error);

        error.Should().BeEmpty();
        request!.RestoreId.Should().Be(RestoreId);
        request.JobId.Should().Be(JobId);
        request.SnapshotId.Should().Be("0123abcd");
        request.Paths.Should().Equal("/home/a", "/C/Users/b c");
        request.ToString().Should().NotContain("/home/a");
    }

    [Fact]
    public void NoPath_MeansTheWholeSnapshot()
    {
        FileRestoreCommands.TryCreate(Message(), out _)!.Paths.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/")]
    [InlineData("relative")]
    [InlineData("/a/../etc")]
    [InlineData("/a/./b")]
    [InlineData("/a//b")]
    [InlineData("/a/")]
    [InlineData("/a/*")]
    [InlineData("/a/?")]
    [InlineData("/a/[b]")]
    [InlineData("/a/b]")]
    [InlineData("/a\\b")]
    [InlineData("/a\nb")]
    [InlineData("/a\0b")]
    [InlineData("")]
    public void APathOutsideTheRules_IsRefused(string path)
    {
        FileRestoreCommands.TryCreate(Message("0123abcd", path), out var error).Should().BeNull();
        error.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("0123abc")]
    [InlineData("0123ABCD")]
    [InlineData("--target=/etc")]
    public void ASnapshotOutsideTheRules_IsRefused(string snapshot)
    {
        FileRestoreCommands.TryCreate(Message(snapshot), out _).Should().BeNull();
    }

    [Fact]
    public void BadIds_AndTooManyPaths_AreRefused()
    {
        var badRestore = Message();
        badRestore.RestoreId = "nope";
        var emptyJob = Message();
        emptyJob.JobId = Guid.Empty.ToString();
        var tooMany = Message("0123abcd", [.. Enumerable.Range(0, FileRestoreCommands.MaxPaths + 1).Select(i => $"/f{i}")]);

        FileRestoreCommands.TryCreate(badRestore, out _).Should().BeNull();
        FileRestoreCommands.TryCreate(emptyJob, out _).Should().BeNull();
        FileRestoreCommands.TryCreate(tooMany, out _).Should().BeNull();
        FileRestoreCommands.TryCreate(Message("0123abcd", [.. Enumerable.Range(0, FileRestoreCommands.MaxPaths).Select(i => $"/f{i}")]), out _).Should().NotBeNull();
    }

    [Fact]
    public void TheTargetFolder_IsATimestampAndTheRestoreId_UnderTheRestoreDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "restore");
        var at = new DateTimeOffset(2026, 12, 11, 20, 5, 9, TimeSpan.FromHours(1));

        FileRestoreCommands.TargetDirectory(root, at, RestoreId).Should().Be(Path.Combine(root, "20261211-190509-0193c6a4"));
    }

    [Fact]
    public void RestoreArguments_IncludeEachPath_AndNeverOverwrite()
    {
        var request = FileRestoreCommands.TryCreate(Message("0123abcd", "/home/a", "/srv/b"), out _)!;

        FileRestoreCommands.RestoreArguments(request, "/restore/x").Should().Equal(
            "restore", "--target", "/restore/x", "--include", "/home/a", "--include", "/srv/b", "--", "0123abcd");
        FileRestoreCommands.RestoreArguments(FileRestoreCommands.TryCreate(Message(), out _)!, "/restore/x").Should().Equal(
            "restore", "--target", "/restore/x", "--", "0123abcd");
    }

    [Fact]
    public void TheSummaryLine_IsRead_AndOtherLinesAreIgnored()
    {
        FileRestoreCommands.ParseSummary("""{"message_type":"summary","total_files":2,"files_restored":4,"total_bytes":3,"bytes_restored":3}""")
            .Should().Be(new FileRestoreSummary(2, 4, 3));
        FileRestoreCommands.ParseSummary("""{"message_type":"summary"}""").Should().Be(new FileRestoreSummary(0, 0, 0));
        FileRestoreCommands.ParseSummary("""{"message_type":"status","percent_done":0.5}""").Should().BeNull();
        FileRestoreCommands.ParseSummary("""{"message_type":"summary","files_restored":-3}""").Should().Be(new FileRestoreSummary(0, 0, 0));
        FileRestoreCommands.ParseSummary("not json").Should().BeNull();
        FileRestoreCommands.ParseSummary("{broken").Should().BeNull();
    }

    [Fact]
    public void TheLastError_IsTheMessageOfAJsonError()
    {
        FileRestoreCommands.LastError("""
            {"message_type":"error","error":{"message":"x"}}
            {"message_type":"exit_error","code":1,"message":"Fatal: disk full"}

            """).Should().Be("Fatal: disk full");
        FileRestoreCommands.LastError("plain text\n").Should().Be("plain text");
        FileRestoreCommands.LastError("").Should().BeNull();
    }
}
