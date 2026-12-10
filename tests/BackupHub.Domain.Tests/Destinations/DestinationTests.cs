using BackupHub.Domain.Destinations;

namespace BackupHub.Domain.Tests.Destinations;

public sealed class DestinationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_StartsPending_WithATrimmedName()
    {
        var destination = Destination.Create(Guid.NewGuid(), "  Drive perso ", "BackupHub", "cipher", Now);

        destination.Name.Should().Be("Drive perso");
        destination.Type.Should().Be(DestinationType.GoogleDrive);
        destination.Status.Should().Be(DestinationStatus.Pending);
        destination.RootFolder.Should().Be("BackupHub");
        destination.CreatedAt.Should().Be(Now);
        destination.UpdatedAt.Should().Be(Now);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("a\nb")]
    public void Name_Invalid_IsRefused(string? name)
    {
        Destination.TryNormalizeName(name, out _, out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
        var create = () => Destination.Create(Guid.NewGuid(), name!, "BackupHub", "cipher", Now);
        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Name_AtTheLimit_IsAccepted_AndOneMoreIsRefused()
    {
        Destination.TryNormalizeName(new string('a', Destination.NameMaxLength), out _, out _).Should().BeTrue();
        Destination.TryNormalizeName(new string('a', Destination.NameMaxLength + 1), out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("BackupHub", "BackupHub")]
    [InlineData("  Sauvegardes/Serveurs  ", "Sauvegardes/Serveurs")]
    [InlineData("a b/c d", "a b/c d")]
    [InlineData(null, "BackupHub")]
    [InlineData("", "BackupHub")]
    public void RootFolder_Valid_IsNormalised(string? input, string expected)
    {
        Destination.TryNormalizeRootFolder(input, out var normalized, out var error).Should().BeTrue(error);

        normalized.Should().Be(expected);
    }

    [Theory]
    [InlineData("/BackupHub")]
    [InlineData("BackupHub/")]
    [InlineData("a//b")]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("a:b")]
    public void RootFolder_Invalid_IsRefused(string input)
    {
        Destination.TryNormalizeRootFolder(input, out _, out var error).Should().BeFalse();

        error.Should().NotBeEmpty();
    }

    [Fact]
    public void RootFolder_TooLong_IsRefused()
    {
        Destination.TryNormalizeRootFolder(new string('a', Destination.RootFolderMaxLength + 1), out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("1234-abc.apps.googleusercontent.com", true)]
    [InlineData("  id  ", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("two words", false)]
    [InlineData("a\tb", false)]
    public void OAuthClientId_IsChecked(string? clientId, bool valid)
    {
        Destination.TryNormalizeClientCredential(clientId, "client id", out var normalized, out _).Should().Be(valid);

        if (valid)
        {
            normalized.Should().Be(clientId!.Trim());
        }
    }

    [Fact]
    public void SetConfiguration_ConnectsOnlyWhenAskedTo_AndDropsAPendingAuthorization()
    {
        var destination = Destination.Create(Guid.NewGuid(), "d", "BackupHub", "c1", Now);
        destination.BeginAuthorization("hash", Now);

        destination.SetConfiguration("c2", connected: true, Now.AddMinutes(1));

        destination.EncryptedRcloneConfig.Should().Be("c2");
        destination.Status.Should().Be(DestinationStatus.Connected);
        destination.OAuthNonceHash.Should().BeNull();
        destination.UpdatedAt.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void SetConfiguration_WithoutAToken_GoesBackToPending()
    {
        var destination = Destination.Create(Guid.NewGuid(), "d", "BackupHub", "c1", Now);
        destination.SetConfiguration("c2", connected: true, Now);

        destination.SetConfiguration("c3", connected: false, Now);

        destination.Status.Should().Be(DestinationStatus.Pending);
    }

    [Fact]
    public void ConsumeAuthorization_SucceedsOnce_ForTheRightNonce()
    {
        var destination = Destination.Create(Guid.NewGuid(), "d", "BackupHub", "c", Now);
        destination.BeginAuthorization("hash-1", Now);

        destination.TryConsumeAuthorization("hash-1").Should().BeTrue();
        destination.TryConsumeAuthorization("hash-1").Should().BeFalse();
        destination.OAuthNonceHash.Should().BeNull();
    }

    [Fact]
    public void ConsumeAuthorization_WithAnotherNonce_FailsAndStillConsumes()
    {
        var destination = Destination.Create(Guid.NewGuid(), "d", "BackupHub", "c", Now);
        destination.BeginAuthorization("hash-1", Now);

        destination.TryConsumeAuthorization("hash-2").Should().BeFalse();

        // A wrong attempt burns the pending authorization: the administrator starts again.
        destination.TryConsumeAuthorization("hash-1").Should().BeFalse();
    }

    [Fact]
    public void BeginAuthorization_Twice_ReplacesTheFirstNonce()
    {
        var destination = Destination.Create(Guid.NewGuid(), "d", "BackupHub", "c", Now);
        destination.BeginAuthorization("hash-1", Now);
        destination.BeginAuthorization("hash-2", Now);

        destination.TryConsumeAuthorization("hash-1").Should().BeFalse();
    }

    [Fact]
    public void Update_ChangesTheNameAndTheFolder()
    {
        var destination = Destination.Create(Guid.NewGuid(), "d", "BackupHub", "c", Now);

        destination.Update("  nouveau ", "Autre/Dossier", Now.AddHours(1));

        destination.Name.Should().Be("nouveau");
        destination.RootFolder.Should().Be("Autre/Dossier");
        destination.UpdatedAt.Should().Be(Now.AddHours(1));
    }
}
