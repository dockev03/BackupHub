using BackupHub.Application.Audit;

namespace BackupHub.Server.Audit;

/// <summary>
/// Client IP of the current request. <c>ForwardedHeaders</c> has already replaced the socket address with the
/// <c>X-Forwarded-For</c> value, but only when the request came from a trusted proxy (S2, S18).
/// </summary>
internal sealed class HttpAuditSource(IHttpContextAccessor accessor) : IAuditSource
{
    public string? SourceIp
    {
        get
        {
            var address = accessor.HttpContext?.Connection.RemoteIpAddress;
            if (address is null)
            {
                return null;
            }

            return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        }
    }
}
