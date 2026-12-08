using BackupHub.Application.Agents;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using Google.Protobuf;
using Grpc.Core;

namespace BackupHub.Server.Agents;

/// <summary>
/// <c>Enrollment.Enroll</c>. Unknown, expired and consumed tokens get the same answer (PROTOCOL.md); the token and
/// the request are never logged.
/// </summary>
internal sealed class EnrollmentGrpcService(IAgentEnrollment enrollment, EnrollmentRateLimiter rateLimiter) : Enrollment.EnrollmentBase
{
    internal const string RefusedMessage = "Enrollment refused.";

    public override async Task<EnrollResponse> Enroll(EnrollRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var address = context.GetHttpContext().Connection.RemoteIpAddress;
        var partition = (address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address)?.ToString() ?? "unknown";
        if (!rateLimiter.TryAcquire(partition))
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many enrollment attempts."));
        }

        var info = request.Info;
        var description = info is null
            ? null
            : AgentDescription.TryCreate(info.Hostname, info.Os, info.OsVersion, info.Arch, info.AgentVersion, info.ResticVersion, info.RcloneVersion, out _);
        if (description is null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid agent information."));
        }

        var result = await enrollment.EnrollAsync(
            new EnrollmentRequest(request.EnrollmentToken, request.CsrDer.Memory, description),
            context.CancellationToken);

        return result.Outcome switch
        {
            EnrollmentOutcome.Enrolled => new EnrollResponse
            {
                AgentId = result.AgentId.ToString(),
                CertificateDer = ByteString.CopyFrom(result.CertificateDer),
                CaCertificateDer = ByteString.CopyFrom(result.CaCertificateDer),
            },
            EnrollmentOutcome.InvalidRequest => throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid certificate request.")),
            _ => throw new RpcException(new Status(StatusCode.PermissionDenied, RefusedMessage)),
        };
    }
}
