using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>Section <c>BackupHub:Destinations:Google</c>: the Google OAuth endpoints and the flow's limits.</summary>
public sealed class GoogleOAuthOptions
{
    public const string SectionName = "BackupHub:Destinations:Google";

    /// <summary><c>drive.file</c>: rclone sees only the files it created, which is enough for the repositories (S6).</summary>
    public const string DefaultScope = "https://www.googleapis.com/auth/drive.file";

    [Required]
    public string AuthorizationEndpoint { get; set; } = "https://accounts.google.com/o/oauth2/v2/auth";

    [Required]
    public string TokenEndpoint { get; set; } = "https://oauth2.googleapis.com/token";

    [Required]
    public string Scope { get; set; } = DefaultScope;

    /// <summary>How long the browser may take between the start and the callback.</summary>
    [Range(typeof(TimeSpan), "00:01:00", "01:00:00")]
    public TimeSpan StateLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Timeout of the code exchange with Google.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:02:00")]
    public TimeSpan TokenRequestTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>Endpoints must be HTTPS; plain HTTP is accepted on a loopback address only (tests and local fakes).</summary>
internal sealed class GoogleOAuthOptionsValidator : IValidateOptions<GoogleOAuthOptions>
{
    public ValidateOptionsResult Validate(string? name, GoogleOAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        Check(options.AuthorizationEndpoint, nameof(options.AuthorizationEndpoint), failures);
        Check(options.TokenEndpoint, nameof(options.TokenEndpoint), failures);
        if (options.Scope.Any(char.IsWhiteSpace))
        {
            failures.Add($"{SectionPrefix}{nameof(options.Scope)} must be a single scope without spaces.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private const string SectionPrefix = GoogleOAuthOptions.SectionName + ":";

    private static void Check(string? value, string name, List<string> failures)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query))
        {
            failures.Add($"{SectionPrefix}{name} must be an HTTPS URL (HTTP only on a loopback address), without credentials or query.");
        }
    }
}
