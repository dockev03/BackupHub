using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// Enrolls an agent: the token gives the tenant (S19), the CA signs the agent's request, the agent, its certificate
/// and the consumed token are saved together. Every refusal looks the same to the caller (PROTOCOL.md).
/// </summary>
internal sealed class EfAgentEnrollment(
    BackupHubDbContext db,
    IPlatformAgentDirectory directory,
    ITenantScope tenantScope,
    ICertificateAuthority authority,
    TimeProvider timeProvider,
    IAuditLog audit) : IAgentEnrollment
{
    private const string TokenReason = "token";
    private const string RequestReason = "request";

    public async Task<EnrollmentResult> EnrollAsync(EnrollmentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var description = request.Description;
        if (string.IsNullOrEmpty(request.Token) || request.Token.Length > EnrollmentTokenSecret.MaxLength)
        {
            return await RefuseAsync(EnrollmentOutcome.InvalidToken, TokenReason, description, cancellationToken);
        }

        var hash = EnrollmentTokenSecret.Hash(request.Token);
        if (await directory.ResolveTenantByEnrollmentTokenHashAsync(hash, cancellationToken) is not { } tenantId)
        {
            return await RefuseAsync(EnrollmentOutcome.InvalidToken, TokenReason, description, cancellationToken);
        }

        // From here on, every query is filtered on the token's tenant, and the agent belongs to it.
        tenantScope.Enter(tenantId);
        var token = await db.EnrollmentTokens.SingleAsync(t => t.TokenHash == hash, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (!token.IsUsable(now))
        {
            return await RefuseAsync(EnrollmentOutcome.InvalidToken, TokenReason, description, cancellationToken);
        }

        var agentId = Guid.CreateVersion7(now);
        IssuedCertificate issued;
        try
        {
            issued = authority.IssueAgentCertificate(request.CsrDer, agentId);
        }
        catch (InvalidCertificateRequestException)
        {
            // The token stays usable: the agent can fix its request and try again.
            return await RefuseAsync(EnrollmentOutcome.InvalidRequest, RequestReason, description, cancellationToken);
        }

        var agent = Agent.Enroll(agentId, description, now);
        token.Consume(agentId, now);
        db.Agents.Add(agent);
        db.AgentCertificates.Add(AgentCertificate.Create(
            Guid.CreateVersion7(now), agentId, issued.Thumbprint, issued.SerialNumber, issued.NotBefore, issued.NotAfter));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another enrolment consumed the token first.
            db.ChangeTracker.Clear();
            return await RefuseAsync(EnrollmentOutcome.InvalidToken, TokenReason, description, cancellationToken);
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentEnrolled, true)
            {
                AgentId = agentId,
                Target = agent.Name,
                Details = new Dictionary<string, string>
                {
                    ["tokenId"] = token.Id.ToString(),
                    ["os"] = agent.Os,
                    ["arch"] = agent.Arch,
                },
            },
            cancellationToken);

        return new EnrollmentResult(EnrollmentOutcome.Enrolled, agentId, issued.Der, authority.CertificateDer);
    }

    private async Task<EnrollmentResult> RefuseAsync(EnrollmentOutcome outcome, string reason, AgentDescription description, CancellationToken cancellationToken)
    {
        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentEnrollmentRefused, false)
            {
                Target = description.Hostname,
                Details = new Dictionary<string, string> { ["reason"] = reason },
            },
            cancellationToken);
        return EnrollmentResult.Refused(outcome);
    }
}
