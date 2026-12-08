using System.Net;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Configuration;

/// <summary>Cross-field rules that data annotations cannot express.</summary>
internal sealed class UiOptionsValidator : IValidateOptions<UiOptions>
{
    public ValidateOptionsResult Validate(string? name, UiOptions options)
    {
        var failures = new List<string>();
        if (options.HttpsPort is null && options.HttpPort is null)
        {
            failures.Add("At least one of BackupHub:Ui:HttpsPort and BackupHub:Ui:HttpPort must be set.");
        }

        if (options.HttpsPort is null && !options.AllowInsecureHttp)
        {
            failures.Add("BackupHub:Ui:HttpsPort can only be empty when BackupHub:Ui:AllowInsecureHttp is true.");
        }

        if (options.AllowInsecureHttp && options.HttpPort is null)
        {
            failures.Add("BackupHub:Ui:AllowInsecureHttp requires BackupHub:Ui:HttpPort.");
        }

        if (options.HttpsPort is not null && options.HttpsPort == options.HttpPort)
        {
            failures.Add("BackupHub:Ui:HttpsPort and BackupHub:Ui:HttpPort must differ.");
        }

        if (string.IsNullOrWhiteSpace(options.Tls.CertificatePath) && !string.IsNullOrWhiteSpace(options.Tls.KeyPath))
        {
            failures.Add("BackupHub:Ui:Tls:KeyPath requires BackupHub:Ui:Tls:CertificatePath.");
        }

        foreach (var entry in ConfigurationLists.Split(options.Tls.SubjectAltNames))
        {
            if (!IPAddress.TryParse(entry, out _) && Uri.CheckHostName(entry) != UriHostNameType.Dns)
            {
                failures.Add($"BackupHub:Ui:Tls:SubjectAltNames: '{entry}' is neither an IP address nor a DNS name.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal sealed class ServerOptionsValidator : IValidateOptions<ServerOptions>
{
    public ValidateOptionsResult Validate(string? name, ServerOptions options)
    {
        var failures = new List<string>();
        if (options.PublicUrl is not null
            && (!options.PublicUrl.IsAbsoluteUri || (options.PublicUrl.Scheme != Uri.UriSchemeHttps && options.PublicUrl.Scheme != Uri.UriSchemeHttp)))
        {
            failures.Add("BackupHub:PublicUrl must be an absolute http(s) URL.");
        }

        foreach (var entry in ConfigurationLists.Split(options.TrustedProxies))
        {
            if (!IPAddress.TryParse(entry, out _) && !IPNetwork.TryParse(entry, out _))
            {
                failures.Add($"BackupHub:TrustedProxies: '{entry}' is neither an IP address nor a CIDR network.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal static class ConfigurationLists
{
    /// <summary>Splits a comma-separated setting (friendlier than indexed keys in environment variables).</summary>
    public static IEnumerable<string> Split(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

internal sealed class AgentsOptionsValidator(IOptions<UiOptions> ui) : IValidateOptions<BackupHub.Infrastructure.Agents.AgentsOptions>
{
    public ValidateOptionsResult Validate(string? name, BackupHub.Infrastructure.Agents.AgentsOptions options)
    {
        var failures = new List<string>();
        var uiOptions = ui.Value;
        if (options.Port == uiOptions.HttpsPort || options.Port == uiOptions.HttpPort)
        {
            failures.Add("BackupHub:Agents:Port must differ from the UI ports.");
        }

        if (options.CertificateRenewalWindow >= options.CertificateLifetime)
        {
            failures.Add("BackupHub:Agents:CertificateRenewalWindow must be shorter than BackupHub:Agents:CertificateLifetime.");
        }

        if (options.OfflineAfter <= options.HeartbeatInterval)
        {
            failures.Add("BackupHub:Agents:OfflineAfter must be longer than BackupHub:Agents:HeartbeatInterval.");
        }

        foreach (var entry in ConfigurationLists.Split(options.SubjectAltNames))
        {
            if (!IPAddress.TryParse(entry, out _) && Uri.CheckHostName(entry) != UriHostNameType.Dns)
            {
                failures.Add($"BackupHub:Agents:SubjectAltNames: '{entry}' is neither an IP address nor a DNS name.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
