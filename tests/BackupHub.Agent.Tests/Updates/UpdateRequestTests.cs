using BackupHub.Agent.Updates;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Updates;

/// <summary>10b-2: the forms of an UpdateAgent command the agent accepts before downloading anything.</summary>
public sealed class UpdateRequestTests
{
    private static UpdateAgent Valid() => new()
    {
        UpdateId = Guid.NewGuid().ToString("D"),
        Version = "1.2.3",
        SizeBytes = 1000,
        Sha256 = new string('A', 64),
        Signature = "untrusted comment: x\nRW\ntrusted comment: y\nZZ\n",
    };

    [Fact]
    public void ValidCommand_IsAccepted_WithALowercaseChecksum()
    {
        var request = UpdateRequest.TryCreate(Valid(), out _);

        request.Should().NotBeNull();
        request!.Sha256.Should().Be(new string('a', 64));
        request.SizeBytes.Should().Be(1000);
    }

    public static TheoryData<string> InvalidCommands() => ["id", "emptyId", "version", "versionSuffix", "size0", "sizeHuge", "sha", "signatureEmpty", "signatureLong"];

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public void MalformedCommand_IsRefused(string field)
    {
        var command = Valid();
        switch (field)
        {
            case "id": command.UpdateId = "not-a-guid"; break;
            case "emptyId": command.UpdateId = Guid.Empty.ToString("D"); break;
            case "version": command.Version = "1.2"; break;
            case "versionSuffix": command.Version = "1.2.3-beta"; break;
            case "size0": command.SizeBytes = 0; break;
            case "sizeHuge": command.SizeBytes = UpdateRequest.MaxPackageBytes + 1; break;
            case "sha": command.Sha256 = new string('g', 64); break;
            case "signatureEmpty": command.Signature = string.Empty; break;
            case "signatureLong": command.Signature = new string('x', UpdateRequest.MaxSignatureLength + 1); break;
        }

        UpdateRequest.TryCreate(command, out var error).Should().BeNull();
        error.Should().NotBeEmpty();
    }
}
