using System.Security.Claims;
using System.Threading.RateLimiting;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure;
using BackupHub.Server.Audit;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Auth;

/// <summary>Authentication, authorization, anti-forgery and rate limiting of the UI (SECURITY.md S1, S2, S18).</summary>
internal static class AuthSetup
{
    /// <summary>Claim set by Identity once the second factor has been checked in this session.</summary>
    public const string MfaClaimType = "amr";
    public const string MfaClaimValue = "mfa";

    /// <summary>Signed in with the password only, while the second factor still has to be enrolled.</summary>
    public const string TwoFactorEnrollmentPolicy = "TwoFactorEnrollment";

    /// <summary>Read access: <see cref="Roles.Admin"/> or <see cref="Roles.Viewer"/>.</summary>
    public const string ReaderPolicy = "Reader";

    public const string AdminPolicy = "Admin";

    public const string RateLimitPolicy = "auth";

    /// <summary>Readable by the front, sent back in <see cref="XsrfHeaderName"/>.</summary>
    public const string XsrfCookieName = "XSRF-TOKEN";
    public const string XsrfHeaderName = "X-XSRF-TOKEN";

    /// <summary>Neutral cookie names (white label). <c>__Host-</c> binds them to this origin over HTTPS.</summary>
    private const string SessionCookieName = "session";
    private const string TwoFactorCookieName = "session-2fa";
    private const string AntiforgeryCookieName = "af";
    private const string HostPrefix = "__Host-";

    public static IServiceCollection AddBackupHubAuth(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<PasskeyOptions>().BindConfiguration(PasskeyOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();

        services.AddBackupHubIdentity(_ => { });
        services.AddOptions<IdentityOptions>().Configure<IOptions<AuthOptions>>((identity, authOptions) =>
        {
            var auth = authOptions.Value;
            identity.Password.RequiredLength = auth.PasswordMinLength;
            identity.Password.RequireDigit = false;
            identity.Password.RequireLowercase = false;
            identity.Password.RequireUppercase = false;
            identity.Password.RequireNonAlphanumeric = false;
            identity.Password.RequiredUniqueChars = 1;
            identity.Lockout.AllowedForNewUsers = true;
            identity.Lockout.MaxFailedAccessAttempts = auth.LockoutMaxFailedAttempts;
            identity.Lockout.DefaultLockoutTimeSpan = auth.LockoutDuration;
            identity.SignIn.RequireConfirmedAccount = false;
            identity.SignIn.RequireConfirmedEmail = false;
        });

        // Passkeys as second factor (10c-1, ADR-0018): no attestation (no vendor check), user verification and
        // discoverable credentials preferred, the relying party id from the configuration or else the request host.
        services.AddOptions<IdentityPasskeyOptions>().Configure<IOptions<PasskeyOptions>>((passkey, options) =>
        {
            passkey.ServerDomain = string.IsNullOrEmpty(options.Value.ServerDomain) ? null : options.Value.ServerDomain;
            passkey.AttestationConveyancePreference = "none";
            passkey.UserVerificationRequirement = "preferred";
            passkey.ResidentKeyRequirement = "preferred";
            passkey.AuthenticatorTimeout = PasskeyState.Lifetime;
        });
        services.AddMemoryCache();
        services.AddSingleton<PasskeyState>();
        services.AddScoped<SecondFactorVerifier>();

        ConfigureCookie(services, IdentityConstants.ApplicationScheme, SessionCookieName, sliding: true);
        ConfigureCookie(services, IdentityConstants.TwoFactorUserIdScheme, TwoFactorCookieName, sliding: false);

        // The security stamp check reads the user, so the tenant must be in scope before it runs; a session without
        // tenant claim (issued before multi-tenant) is refused (S19).
        services.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, cookie =>
        {
            var validateStamp = cookie.Events.OnValidatePrincipal;
            cookie.Events.OnValidatePrincipal = async context =>
            {
                if (TenantResolutionMiddleware.FromPrincipal(context.Principal) is not { } tenantId)
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                    return;
                }

                context.HttpContext.RequestServices.GetRequiredService<ITenantScope>().Enter(tenantId);
                await validateStamp(context);
            };
        });

        services.Configure<SecurityStampValidatorOptions>(options =>
        {
            // Checked on every request: logout, 2FA changes and password changes end every session at once (S1).
            options.ValidationInterval = TimeSpan.Zero;
            // Identity rebuilds the principal from the database and would drop the "second factor done" claim.
            options.OnRefreshingPrincipal = context =>
            {
                if (context.CurrentPrincipal?.HasClaim(MfaClaimType, MfaClaimValue) == true
                    && context.NewPrincipal?.Identity is ClaimsIdentity identity
                    && !identity.HasClaim(MfaClaimType, MfaClaimValue))
                {
                    identity.AddClaim(new Claim(MfaClaimType, MfaClaimValue));
                }

                return Task.CompletedTask;
            };
        });

        // Every endpoint requires password + second factor unless it says otherwise (S1). An endpoint with its own
        // policy replaces the fallback, so every named policy starts from the same requirement.
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(FullyAuthenticated().Build())
            .SetDefaultPolicy(FullyAuthenticated().Build())
            .AddPolicy(TwoFactorEnrollmentPolicy, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(ReaderPolicy, FullyAuthenticated().RequireRole(Roles.Admin, Roles.Viewer).Build())
            .AddPolicy(AdminPolicy, FullyAuthenticated().RequireRole(Roles.Admin).Build());

        services.AddAntiforgery();
        services.AddOptions<AntiforgeryOptions>().Configure<IOptions<UiOptions>>((antiforgery, ui) =>
        {
            antiforgery.HeaderName = XsrfHeaderName;
            antiforgery.SuppressXFrameOptionsHeader = true;
            antiforgery.Cookie.Name = CookieName(AntiforgeryCookieName, ui.Value);
            antiforgery.Cookie.HttpOnly = true;
            antiforgery.Cookie.SameSite = SameSiteMode.Strict;
            antiforgery.Cookie.SecurePolicy = SecurePolicy(ui.Value);
            antiforgery.Cookie.Path = "/";
        });

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(RateLimitPolicy, context =>
            {
                var auth = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value;
                // The address is the one resolved through the trusted proxies only (ForwardedHeaders runs first).
                var partition = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(partition, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = auth.RateLimitPermitLimit,
                    Window = auth.RateLimitWindow,
                    QueueLimit = 0,
                });
            });
        });

        // Cookies, anti-forgery tokens and the secrets stored in the database (ITenantDataProtector) use this key ring:
        // it lives in data/keys (0700), encrypted with a certificate kept outside the volume (S5).
        services.AddOptions<DataProtectionKeyOptions>().BindConfiguration(DataProtectionKeyOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<DataProtectionKeyOptions>, DataProtectionKeyOptionsValidator>();
        var dataProtection = services.AddDataProtection();
        services.AddOptions<KeyManagementOptions>().Configure<IOptions<ServerOptions>, IHostEnvironment, ILoggerFactory>(
            (keys, server, environment, loggerFactory) =>
                keys.XmlRepository = new FileSystemXmlRepository(CreatePrivateDirectory(KeysDirectory(server.Value, environment)), loggerFactory));

        // The certificates are needed while registering; an invalid one is reported by the validator at startup.
        var keyOptions = configuration.GetSection(DataProtectionKeyOptions.SectionName).Get<DataProtectionKeyOptions>() ?? new();
        var certificates = DataProtectionCertificates.TryLoad(keyOptions, environment.ContentRootPath, []);
        if (certificates is not null)
        {
            dataProtection.ProtectKeysWithCertificate(certificates.Current).UnprotectKeysWithAnyCertificate(certificates.All);
            services.AddSingleton(certificates);
        }

        services.AddHostedService<KeyRingProtection>();

        services.AddHttpContextAccessor();
        services.AddSingleton<IAuditSource, HttpAuditSource>();
        return services;
    }

    public static WebApplication UseBackupHubAuth(this WebApplication app)
    {
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseMiddleware<AntiforgeryValidationMiddleware>();
        app.UseAuthorization();
        return app;
    }

    /// <summary>Signs in with the "second factor done" claim.</summary>
    public static Task SignInWithSecondFactorAsync<TUser>(this SignInManager<TUser> signInManager, TUser user)
        where TUser : class =>
        signInManager.SignInWithClaimsAsync(user, isPersistent: false, [new Claim(MfaClaimType, MfaClaimValue)]);

    /// <summary>Issues a fresh request token for the current user in the readable <see cref="XsrfCookieName"/> cookie.</summary>
    public static void IssueXsrfToken(HttpContext context, ClaimsPrincipal? user = null)
    {
        var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
        var ui = context.RequestServices.GetRequiredService<IOptions<UiOptions>>().Value;
        if (user is not null)
        {
            // Tokens are bound to the user: after a sign-in or sign-out, issue it for the new identity.
            context.User = user;
        }

        var tokens = antiforgery.GetAndStoreTokens(context);
        context.Response.Cookies.Append(XsrfCookieName, tokens.RequestToken!, new CookieOptions
        {
            HttpOnly = false,
            SameSite = SameSiteMode.Strict,
            Secure = !ui.AllowInsecureHttp,
            Path = "/",
            IsEssential = true,
        });
    }

    private static AuthorizationPolicyBuilder FullyAuthenticated() =>
        new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireClaim(MfaClaimType, MfaClaimValue);

    private static void ConfigureCookie(IServiceCollection services, string scheme, string name, bool sliding)
    {
        services.AddOptions<CookieAuthenticationOptions>(scheme).Configure<IOptions<UiOptions>, IOptions<AuthOptions>>((cookie, ui, auth) =>
        {
            cookie.Cookie.Name = CookieName(name, ui.Value);
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SameSite = SameSiteMode.Strict;
            cookie.Cookie.SecurePolicy = SecurePolicy(ui.Value);
            cookie.Cookie.Path = "/";
            if (sliding)
            {
                cookie.ExpireTimeSpan = auth.Value.SessionLifetime;
                cookie.SlidingExpiration = true;
            }

            // An API: status codes, never a redirect to a login page.
            cookie.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            cookie.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
    }

    /// <summary>The <c>Secure</c> flag is only dropped in the explicit plain HTTP mode (S1, S18).</summary>
    private static CookieSecurePolicy SecurePolicy(UiOptions ui) =>
        ui.AllowInsecureHttp ? CookieSecurePolicy.None : CookieSecurePolicy.Always;

    internal static string CookieName(string name, UiOptions ui) => ui.AllowInsecureHttp ? name : HostPrefix + name;

    /// <summary>Folder of the Data Protection key ring.</summary>
    public static string KeysDirectory(ServerOptions server, IHostEnvironment environment) =>
        Path.Combine(Path.GetFullPath(server.DataDirectory, environment.ContentRootPath), "keys");

    private static DirectoryInfo CreatePrivateDirectory(string path)
    {
        var directory = Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return directory;
    }
}
