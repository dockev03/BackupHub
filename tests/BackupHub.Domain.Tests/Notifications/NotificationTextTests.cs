using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class NotificationTextTests
{
    [Theory]
    [InlineData("Fatal: unable to open repo at rclone:https://alice:hunter2@example.org/repo", "hunter2")]
    [InlineData("pg_dump failed: password=hunter2 host=db", "hunter2")]
    [InlineData("RESTIC_PASSWORD: \"hunter 2\" rejected", "hunter 2")]
    [InlineData("api_key=sk-live-abc rejected", "sk-live-abc")]
    [InlineData("401 with Authorization: Bearer eyJhbGciOiJIUzI1NiJ9", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("token 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08 is invalid", "9f86d081884c7d659a2feaa0c55ad015")]
    public void TheCredentials_AreMasked(string raw, string secret)
    {
        var cleaned = NotificationText.Clean(raw);

        cleaned.Should().NotContain(secret).And.Contain(NotificationText.Mask);
    }

    [Fact]
    public void APlainMessage_AndAPath_AreKept()
    {
        NotificationText.Clean("Fatal: /srv/data/very/long/path/to/some_directory_name/file.txt is not readable")
            .Should().Be("Fatal: /srv/data/very/long/path/to/some_directory_name/file.txt is not readable");
    }

    [Fact]
    public void TheControlCharacters_AreRemoved_AndTheLengthBounded()
    {
        NotificationText.Clean("line 1\r\n\tline 2\u001b[31m").Should().Be("line 1 line 2 [31m");

        var cleaned = NotificationText.Clean(new string('a', 20) + " " + string.Join(' ', Enumerable.Repeat("word", 200)), 50);
        cleaned.Should().HaveLength(50).And.EndWith("...");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void AnEmptyText_GivesNull(string? raw)
    {
        NotificationText.Clean(raw).Should().BeNull();
    }
}
