using System.Security.Cryptography;
using System.Text;
using BackupHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Server.Setup;

/// <summary>
/// First-run setup (S1, W06). While no user exists, a random token is generated at startup and written once to the
/// logs; it authorises the creation of the first administrator, then setup is closed for good. Only the token's hash
/// is kept, in memory: a restart before setup simply prints a new one.
/// </summary>
internal sealed partial class SetupTokenService(IServiceScopeFactory scopeFactory, ILogger<SetupTokenService> logger) : IHostedService, IDisposable
{
    private const int TokenBytes = 32;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private byte[]? _tokenHash;
    private volatile bool _closed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (await AnyUserAsync(cancellationToken))
        {
            _closed = true;
            return;
        }

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(TokenBytes));
        _tokenHash = Hash(token);
        LogSetupToken(logger, token);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>True until the first user exists.</summary>
    public async Task<bool> IsOpenAsync(CancellationToken cancellationToken)
    {
        if (_closed || _tokenHash is null)
        {
            return false;
        }

        // A user may have been created another way (another instance, CLI): close setup for good.
        if (await AnyUserAsync(cancellationToken))
        {
            Close();
            return false;
        }

        return true;
    }

    /// <summary>Constant-time comparison of the presented token.</summary>
    public bool Verify(string? token)
    {
        var expected = _tokenHash;
        return expected is not null && !string.IsNullOrEmpty(token) && CryptographicOperations.FixedTimeEquals(Hash(token), expected);
    }

    /// <summary>Runs <paramref name="action"/> alone, so two concurrent requests cannot both create an administrator.</summary>
    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Forgets the token: setup endpoints answer 404 from now on.</summary>
    public void Close()
    {
        _closed = true;
        _tokenHash = null;
    }

    public void Dispose() => _lock.Dispose();

    private async Task<bool> AnyUserAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().Users;
        return await users.AnyAsync(cancellationToken);
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    [LoggerMessage(Level = LogLevel.Warning, Message = "No account exists yet. Initial setup token (shown once, valid until the first administrator is created): {SetupToken}")]
    private static partial void LogSetupToken(ILogger logger, string setupToken);
}
