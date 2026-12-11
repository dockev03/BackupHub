using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Infrastructure.Tls;
using BackupHub.Server.Hosting;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>ADR-0012 on real sockets: HTTPS 8443, HTTP 8080 redirect or disabled, plain HTTP mode.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class KestrelTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Https_ServesTheUiWithTheSelfSignedCertificate()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();

        var (status, certificate) = await GetOverHttpsAsync(factory.HttpsPort, "/health/live");

        status.Should().Be(HttpStatusCode.OK);
        using var onDisk = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(factory.DataDirectory, "tls", TlsCertificateProvider.CertificateFileName));
        certificate.Thumbprint.Should().Be(onDisk.Thumbprint);
    }

    [Fact]
    public async Task Https_SelfSignedCertificateSurvivesARestart()
    {
        string firstThumbprint;
        string dataDirectory;
        string connectionString;
        await using (var first = await ServerFactory.CreateAsync(postgres))
        {
            first.StartKestrel();
            firstThumbprint = (await GetOverHttpsAsync(first.HttpsPort, "/health/live")).Certificate.Thumbprint;
            dataDirectory = first.DataDirectory;
            connectionString = first.ConnectionString;
        }

        // Ports are picked when the factory is created: create it right before starting it, so that no other test
        // (or outgoing connection) takes them in between.
        await using var second = await ServerFactory.CreateAsync(postgres, dataDirectory: dataDirectory, connectionString: connectionString);
        second.StartKestrel();

        (await GetOverHttpsAsync(second.HttpsPort, "/health/live")).Certificate.Thumbprint.Should().Be(firstThumbprint);
    }

    [Fact]
    public async Task Https_UsesTheProvidedCertificate()
    {
        var (certPath, keyPath) = TestCertificates.WritePem("ui.example.test");
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:Tls:CertificatePath"] = certPath,
            ["BackupHub:Ui:Tls:KeyPath"] = keyPath,
        });
        factory.StartKestrel();

        var (_, certificate) = await GetOverHttpsAsync(factory.HttpsPort, "/health/live");

        certificate.Subject.Should().Be("CN=ui.example.test");
        Directory.Exists(Path.Combine(factory.DataDirectory, "tls")).Should().BeFalse();
    }

    [Fact]
    public async Task Http_RedirectsToHttps()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();

        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{factory.HttpPort}/agents?x=1"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
        response.Headers.Location.Should().Be(new Uri($"https://127.0.0.1:{factory.HttpsPort}/agents?x=1"));
    }

    [Fact]
    public async Task Http_RedirectTargetsThePublicHttpsPort()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = "https://backup.example.test",
        });
        factory.StartKestrel();

        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{factory.HttpPort}/"), Ct);

        response.Headers.Location!.Port.Should().Be(443);
    }

    [Fact]
    public async Task Http_CanBeDisabled()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:HttpPort"] = string.Empty,
        });
        factory.StartKestrel();

        (await GetOverHttpsAsync(factory.HttpsPort, "/health/live")).Status.Should().Be(HttpStatusCode.OK);
        // HTTPS only: the UI port and the agents channel port.
        ListeningAddresses(factory).Should().OnlyContain(address => address.StartsWith("https://", StringComparison.Ordinal))
            .And.HaveCount(2);
    }

    [Fact]
    public async Task InsecureHttpMode_ServesTheApplicationWithoutRedirect()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        factory.StartKestrel();

        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{factory.HttpPort}/agents"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(ServerFactory.IndexHtml);
        Directory.Exists(Path.Combine(factory.DataDirectory, "tls")).Should().BeFalse("no certificate is needed without HTTPS");
    }

    [Fact]
    public async Task HealthProbe_SucceedsAgainstTheRunningServerOnly()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        string[] Args(string dataDirectory) =>
        [
            HealthProbe.Argument,
            $"--BackupHub:DataDirectory={dataDirectory}",
            $"--BackupHub:Ui:HttpsPort={factory.HttpsPort}",
            $"--BackupHub:Ui:HttpPort={factory.HttpPort}",
        ];

        (await HealthProbe.RunAsync(Args(factory.DataDirectory))).Should().Be(0);

        // A probe expecting another certificate refuses the connection (pinning, no blanket trust).
        var otherData = Directory.CreateTempSubdirectory("bh-other-").FullName;
        var otherSettings = new TlsCertificateSettings(null, null, Path.Combine(otherData, "tls"), ["localhost"]);
        using (new TlsCertificateProvider(otherSettings, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TlsCertificateProvider>.Instance).GetCertificate())
        {
        }

        (await HealthProbe.RunAsync(Args(otherData))).Should().Be(1);
    }

    [Fact]
    public async Task StartKestrel_RetriesOnFreshPorts_WhenAPickedPortWasTakenMeanwhile()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        var takenPort = factory.HttpPort;
        var agentsPort = factory.AgentsPort;
        using var squatter = Occupy(takenPort);

        factory.StartKestrel();

        factory.FailedStarts.Should().Be(1, "the first host could not bind the taken port and was disposed");
        factory.HttpPort.Should().NotBe(takenPort);
        factory.AgentsPort.Should().NotBe(agentsPort, "every picked port is picked again");
        using var client = new HttpClient();
        using var response = await client.GetAsync(new Uri($"http://127.0.0.1:{factory.HttpPort}/health/live"), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StartKestrel_DoesNotChangeAPortGivenByTheTest()
    {
        int givenPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            givenPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var squatter = Occupy(givenPort);
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
            ["BackupHub:Ui:HttpPort"] = givenPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

        var start = factory.StartKestrel;

        start.Should().Throw<IOException>().WithInnerException<Microsoft.AspNetCore.Connections.AddressInUseException>();
        factory.FailedStarts.Should().Be(1, "a test fixing a port (a restart on the same ports) gets no retry");
        factory.HttpPort.Should().Be(givenPort);
    }

    /// <summary>
    /// Holds a port the way Kestrel binds it (dual-stack wildcard, IPv4 wildcard without IPv6), so that Kestrel cannot
    /// listen on it.
    /// </summary>
    private static TcpListener Occupy(int port)
    {
        var listener = Socket.OSSupportsIPv6 ? new TcpListener(IPAddress.IPv6Any, port) : new TcpListener(IPAddress.Any, port);
        if (Socket.OSSupportsIPv6)
        {
            listener.Server.DualMode = true;
        }

        listener.Start();
        return listener;
    }

    /// <summary>GET over HTTPS, accepting any certificate but returning it for assertions.</summary>
    private static async Task<(HttpStatusCode Status, X509Certificate2 Certificate)> GetOverHttpsAsync(int port, string path)
    {
        X509Certificate2? seen = null;
        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    // The test asserts on the certificate afterwards instead of trusting it here.
                    seen = certificate is null ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                    return seen is not null;
                },
            },
        };
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync(new Uri($"https://127.0.0.1:{port}{path}"), Ct);
        return (response.StatusCode, seen ?? throw new InvalidOperationException("No certificate presented."));
    }

    private static ICollection<string> ListeningAddresses(ServerFactory factory) =>
        factory.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses;
}
