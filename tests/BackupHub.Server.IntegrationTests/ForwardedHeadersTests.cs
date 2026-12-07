using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// S2/S18: X-Forwarded-* only from the declared proxies. End-to-end check (real client IP in the audit log only
/// behind a trusted proxy): <see cref="AuditTests.SourceIp_IsTheForwardedOne_OnlyBehindATrustedProxy"/>.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class ForwardedHeadersTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ByDefault_NoProxyIsTrusted_NotEvenLoopback()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);

        var options = factory.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        options.KnownProxies.Should().BeEmpty();
        options.KnownIPNetworks.Should().BeEmpty();
        // Empty lists alone would make the middleware trust any sender.
        options.ForwardedHeaders.Should().Be(ForwardedHeaders.None);
    }

    [Fact]
    public async Task DeclaredProxies_AreTheOnlyOnesTrusted()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:TrustedProxies"] = "10.0.0.5, 172.16.0.0/12",
        });

        var options = factory.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        options.KnownProxies.Select(ip => ip.ToString()).Should().Equal("10.0.0.5");
        options.KnownIPNetworks.Select(network => network.ToString()).Should().Equal("172.16.0.0/12");
        options.ForwardedHeaders.Should().Be(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
    }
}
