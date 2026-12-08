using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// Renews an agent certificate for a new key once the current one is within the renewal window. The tenant is already
/// in scope (from the client certificate, S19): an agent of another tenant is not found.
/// </summary>
internal sealed class EfAgentCertificateRenewal(
    BackupHubDbContext db,
    ICertificateAuthority authority,
    IOptions<AgentsOptions> options,
    TimeProvider timeProvider,
    IAuditLog audit) : IAgentCertificateRenewal
{
    public async Task<CertificateRenewalResult> RenewAsync(CertificateRenewalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = timeProvider.GetUtcNow();
        var agent = await db.Agents.SingleOrDefaultAsync(a => a.Id == request.AgentId && a.Status == AgentStatus.Active, cancellationToken);
        var certificates = await db.AgentCertificates.Where(c => c.AgentId == request.AgentId).ToListAsync(cancellationToken);
        var presented = certificates.SingleOrDefault(c => c.Thumbprint == request.Thumbprint && !c.IsRevoked);
        if (agent is null || presented is null)
        {
            return CertificateRenewalResult.Refused(CertificateRenewalOutcome.NotActive);
        }

        if (!presented.IsRenewalDue(now, options.Value.CertificateRenewalWindow))
        {
            return CertificateRenewalResult.Refused(CertificateRenewalOutcome.NotDue);
        }

        IssuedCertificate issued;
        try
        {
            issued = authority.IssueAgentCertificate(request.CsrDer, agent.Id);
        }
        catch (InvalidCertificateRequestException)
        {
            return CertificateRenewalResult.Refused(CertificateRenewalOutcome.InvalidRequest);
        }

        using (var certificate = X509CertificateLoader.LoadCertificate(issued.Der))
        {
            // A renewal replaces the key: a stolen key must not outlive its certificate.
            if (certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(request.PublicKeyInfo.Span))
            {
                return CertificateRenewalResult.Refused(CertificateRenewalOutcome.InvalidRequest);
            }
        }

        // A successor issued earlier but never used (the agent did not receive or keep it) is dropped.
        foreach (var other in certificates.Where(c => c != presented && !c.IsRevoked))
        {
            other.Revoke(now);
        }

        db.AgentCertificates.Add(AgentCertificate.Create(
            Guid.CreateVersion7(now), agent.Id, issued.Thumbprint, issued.SerialNumber, issued.NotBefore, issued.NotAfter));
        await db.SaveChangesAsync(cancellationToken);

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentCertificateRenewed, true)
            {
                AgentId = agent.Id,
                Target = agent.Name,
                Details = new Dictionary<string, string>
                {
                    ["serialNumber"] = issued.SerialNumber,
                    ["notAfter"] = issued.NotAfter.ToString("O", CultureInfo.InvariantCulture),
                },
            },
            cancellationToken);

        return new CertificateRenewalResult(CertificateRenewalOutcome.Renewed, issued.Der);
    }

    public async Task RetireOthersAsync(Guid agentId, string thumbprint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(thumbprint);
        var now = timeProvider.GetUtcNow();
        var others = await db.AgentCertificates
            .Where(c => c.AgentId == agentId && c.Thumbprint != thumbprint && c.RevokedAt == null)
            .ToListAsync(cancellationToken);
        if (others.Count == 0)
        {
            return;
        }

        foreach (var other in others)
        {
            other.Revoke(now);
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }
}
