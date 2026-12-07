using BackupHub.Contracts.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

namespace BackupHub.Agent.Tests;

public sealed class PingContractTests
{
    [Fact]
    public void PingReply_RoundTrips_ThroughProtobufBinaryFormat()
    {
        var reply = new PingReply
        {
            Nonce = "abc-123",
            ServerTime = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero)),
        };

        var parsed = PingReply.Parser.ParseFrom(reply.ToByteArray());

        parsed.Should().Be(reply);
    }

    [Fact]
    public void PingService_Descriptor_ExposesPingMethod()
    {
        var service = PingService.Descriptor;

        service.FullName.Should().Be("backuphub.v1.PingService");
        service.Methods.Should().ContainSingle(m => m.Name == "Ping");
    }
}
