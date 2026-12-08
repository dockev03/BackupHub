using System.Security.Cryptography;
using BackupHub.Agent.Enrollment;
using Google.Protobuf;

namespace BackupHub.Agent.Tests;

/// <summary>The agent stores nothing the server answered unless it is coherent with what it asked.</summary>
public sealed class EnrollmentResponseValidatorTests : IDisposable
{
    private readonly TestPki _pki = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Guid _agentId = Guid.NewGuid();

    public void Dispose()
    {
        _pki.Dispose();
        _key.Dispose();
    }

    [Fact]
    public void CoherentResponse_IsAccepted()
    {
        var enrolled = EnrollmentResponseValidator.Validate(_pki.Response(_key, _agentId), _key, _pki.Fingerprint);

        enrolled.AgentId.Should().Be(_agentId);
        enrolled.CaDer.Should().Equal(_pki.Ca.RawData);
    }

    public static TheoryData<string> Tampering => new()
    {
        "agent-id-missing", "other-agent-id", "other-key", "other-ca", "not-client-auth", "signed-by-another-key", "garbage-certificate",
    };

    [Theory]
    [MemberData(nameof(Tampering))]
    public void IncoherentResponse_IsRefused(string tampering)
    {
        var response = _pki.Response(_key, _agentId);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherPki = new TestPki();
        switch (tampering)
        {
            case "agent-id-missing": response.AgentId = string.Empty; break;
            case "other-agent-id": response.AgentId = Guid.NewGuid().ToString(); break;
            case "other-key": response.CertificateDer = ByteString.CopyFrom(_pki.Issue(otherKey, _agentId)); break;
            case "other-ca": response.CaCertificateDer = ByteString.CopyFrom(otherPki.Ca.RawData); break;
            case "not-client-auth": response.CertificateDer = ByteString.CopyFrom(_pki.Issue(_key, _agentId, eku: "1.3.6.1.5.5.7.3.1")); break;
            case "signed-by-another-key": response.CertificateDer = ByteString.CopyFrom(_pki.Issue(_key, _agentId, signer: otherKey)); break;
            case "garbage-certificate": response.CertificateDer = ByteString.CopyFromUtf8("not a certificate"); break;
            default: throw new ArgumentOutOfRangeException(nameof(tampering));
        }

        var validate = () => EnrollmentResponseValidator.Validate(response, _key, _pki.Fingerprint);

        validate.Should().Throw<EnrollmentException>().Which.Failure.Should().Be(EnrollmentFailure.InvalidResponse);
    }
}
