namespace BackupHub.Agent.Connection;

/// <summary>
/// Address of the web console that the tray client opens. The <c>consoleUrl</c> of <c>agent.json</c> wins; otherwise
/// the one the server gave in its last <c>Welcome</c> (its <c>BackupHub:PublicUrl</c>), kept in memory only. Never the
/// address of the agents channel: that one is another port of the server and does not serve the console.
/// </summary>
public sealed class ConsoleAddress(Uri? configured)
{
    /// <summary>Longest address accepted from the server.</summary>
    public const int MaxLength = 2048;

    private readonly string? _configured = configured?.AbsoluteUri;
    private volatile string? _received;

    /// <summary>The address to open, or null when neither <c>agent.json</c> nor the server gives one.</summary>
    public string? Current => _configured ?? _received;

    /// <summary>
    /// Keeps the address of a <c>Welcome</c>. An empty value (the server has no public address, or predates the field)
    /// forgets the previous one.
    /// </summary>
    public void Received(Uri? url) => _received = url?.AbsoluteUri;

    /// <summary>
    /// An absolute http(s) address without credentials, at most <see cref="MaxLength"/> characters; anything else is
    /// not an address the tray may hand to the shell.
    /// </summary>
    public static bool TryParse(string? value, out Uri? url)
    {
        url = null;
        if (string.IsNullOrEmpty(value)
            || value.Length > MaxLength
            || !Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrEmpty(parsed.Host)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        url = parsed;
        return true;
    }
}
