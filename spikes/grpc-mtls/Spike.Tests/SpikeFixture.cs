using System.Net;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Spike.Server;
using Microsoft.AspNetCore.Builder;

namespace Spike.Tests;

/// <summary>One CA, one server and a rogue CA shared by the spike tests.</summary>
public sealed class SpikeFixture : IAsyncLifetime
{
    public TestCertificateAuthority Ca { get; } = TestCertificateAuthority.Create();

    public TestCertificateAuthority RogueCa { get; } = TestCertificateAuthority.Create("Rogue CA");

    public WebApplication App { get; private set; } = null!;

    public Uri Address { get; private set; } = null!;

    public IPEndPoint EndPoint => new(IPAddress.Loopback, Address.Port);

    private X509Certificate2 _serverCertificate = null!;

    public async ValueTask InitializeAsync()
    {
        _serverCertificate = Ca.IssueServerCertificate();
        App = SpikeServerHost.Build(_serverCertificate, Ca.RootCertificate);
        await App.StartAsync().ConfigureAwait(false);
        var bound = SpikeServerHost.GetAddress(App);
        Address = new Uri($"https://localhost:{bound.Port}");
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync().ConfigureAwait(false);
        await App.DisposeAsync().ConfigureAwait(false);
        _serverCertificate.Dispose();
        Ca.Dispose();
        RogueCa.Dispose();
    }
}
