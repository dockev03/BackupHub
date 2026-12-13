using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>Section <c>BackupHub:Notifications</c>: the HTTP channels (S12) and the sweeps of the notification engine.</summary>
public sealed class NotificationsOptions
{
    public const string SectionName = "BackupHub:Notifications";

    /// <summary>
    /// Refuses the HTTP channels whose address is private (loopback, RFC 1918, link-local, CGNAT, unique local IPv6).
    /// Off by default: a homelab often notifies a service of its own network (S12).
    /// </summary>
    public bool BlockPrivateNetworks { get; set; }

    /// <summary>Connection and answer time allowed to an HTTP channel.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:01:00")]
    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Bytes of an answer read at most; the rest is not read.</summary>
    [Range(1024, 1024 * 1024)]
    public int MaxResponseBytes { get; set; } = 64 * 1024;

    /// <summary>The Telegram Bot API (a test points it at a fake server).</summary>
    [Required]
    public Uri TelegramApiBaseUrl { get; set; } = new("https://api.telegram.org/");

    /// <summary>How often the offline agents, the certificates and the accounts are looked at.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(1);
}
