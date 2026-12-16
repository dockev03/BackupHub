using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>
/// Test server with its own database, data folder and web root (a fake built front).
/// In-memory by default; <see cref="StartKestrel"/> listens on real sockets for the HTTPS/HTTP tests.
/// </summary>
public sealed class ServerFactory : WebApplicationFactory<Program>
{
    /// <summary>Attempts of <see cref="StartKestrel"/> when a picked port was taken before Kestrel bound it.</summary>
    public const int MaxKestrelStartAttempts = 5;

    private static readonly string[] PortKeys = ["BackupHub:Ui:HttpsPort", "BackupHub:Ui:HttpPort", "BackupHub:Agents:Port"];

    private readonly Dictionary<string, string?> _settings;

    /// <summary>
    /// Port settings picked by <see cref="CreateAsync"/>, re-picked by a retry. Empty when the test fixes a port (a
    /// restart on the same ports): the start is then not retried.
    /// </summary>
    private readonly string[] _pickedPortKeys;

    private ServerFactory(
        string connectionString,
        string dataDirectory,
        IDictionary<string, string?> settings,
        IEnumerable<string> pickedPortKeys)
    {
        _pickedPortKeys = [.. pickedPortKeys];
        ConnectionString = connectionString;
        DataDirectory = dataDirectory;
        WebRoot = Directory.CreateTempSubdirectory("bh-wwwroot-").FullName;
        File.WriteAllText(Path.Combine(WebRoot, "index.html"), IndexHtml);
        Directory.CreateDirectory(Path.Combine(WebRoot, "assets"));
        File.WriteAllText(Path.Combine(WebRoot, "assets", "index-abc123.js"), "console.log('app');");
        File.WriteAllText(Path.Combine(WebRoot, "logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");

        _settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:Default"] = connectionString,
            ["BackupHub:DataDirectory"] = dataDirectory,
            ["Logging:LogLevel:Default"] = "Warning",
        };
        foreach (var (key, value) in settings)
        {
            _settings[key] = value;
        }

        // TestServer requests are https://localhost: they are not redirected and count as HTTPS.
        ClientOptions.BaseAddress = new Uri("https://localhost");
        ClientOptions.AllowAutoRedirect = false;
    }

    public const string IndexHtml = "<!doctype html><html><body><div id=\"root\"></div></body></html>";

    public string ConnectionString { get; }

    public string DataDirectory { get; }

    public string WebRoot { get; }

    /// <summary>Warnings and above written by the server (the setup token among them).</summary>
    public TestLogSink Logs { get; } = new();

    public int HttpsPort => int.Parse(_settings["BackupHub:Ui:HttpsPort"]!, System.Globalization.CultureInfo.InvariantCulture);

    public int HttpPort => int.Parse(_settings["BackupHub:Ui:HttpPort"]!, System.Globalization.CultureInfo.InvariantCulture);

    public int AgentsPort => int.Parse(_settings["BackupHub:Agents:Port"]!, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Number of hosts whose start failed (and that were disposed), for the retry tests.</summary>
    public int FailedStarts { get; private set; }

    /// <summary>Creates a server on a fresh database. Pass <paramref name="dataDirectory"/> to simulate a restart.</summary>
    public static async Task<ServerFactory> CreateAsync(
        PostgresFixture postgres,
        IDictionary<string, string?>? settings = null,
        string? dataDirectory = null,
        string? connectionString = null)
    {
        connectionString ??= await postgres.CreateDatabaseAsync(TestContext.Current.CancellationToken);
        dataDirectory ??= Directory.CreateTempSubdirectory("bh-data-").FullName;
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            // Tests sign in many times from the same address; RateLimitingTests lowers it again.
            ["BackupHub:Auth:RateLimitPermitLimit"] = "100000",
            // The key ring is protected as in production (S5).
            ["BackupHub:DataProtection:CertificatePath"] = TestCertificates.SharedDataProtectionPfx,
            ["BackupHub:DataProtection:CertificatePassword"] = TestCertificates.DataProtectionPassword,
        };
        AssignFreePorts(merged, PortKeys);
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        var given = settings ?? new Dictionary<string, string?>();
        var fixesAPort = PortKeys.Any(key => !string.IsNullOrEmpty(given.TryGetValue(key, out var port) ? port : null));
        var picked = fixesAPort ? [] : PortKeys.Where(key => !given.ContainsKey(key));
        return new ServerFactory(connectionString, dataDirectory, merged, picked);
    }

    /// <summary>
    /// Starts the real Kestrel listeners configured by the application. A picked port is free when the factory is
    /// created but another socket (an outgoing connection takes ephemeral ports too) can grab it before Kestrel binds
    /// it: the start is then retried on fresh ports, unless the test fixed a port.
    /// </summary>
    public void StartKestrel()
    {
        UseKestrel();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                StartServer();
                return;
            }
            catch (Exception e) when (attempt < MaxKestrelStartAttempts && _pickedPortKeys.Length > 0 && IsAddressInUse(e))
            {
                AssignFreePorts(_settings, _pickedPortKeys);
            }
        }
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // The base class keeps no reference to a host whose start throws: dispose it here (its background services
        // may already run) so that StartServer can build a new one.
        var host = builder.Build();
        try
        {
            host.Start();
            return host;
        }
        catch
        {
            FailedStarts++;
            host.Dispose();
            throw;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting (not ConfigureAppConfiguration): Program reads the connection string while building.
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.UseEnvironment("Production");
        builder.UseWebRoot(WebRoot);
        builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(Logs));
    }

    private static bool IsAddressInUse(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is AddressInUseException)
            {
                return true;
            }
        }

        return false;
    }

    private static void AssignFreePorts(Dictionary<string, string?> settings, string[] keys)
    {
        var ports = FreePorts(keys.Length);
        for (var i = 0; i < keys.Length; i++)
        {
            settings[keys[i]] = ports[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Distinct free ports: the listeners stay open until all are picked, otherwise the system can hand out the same
    /// port twice.
    /// </summary>
    private static int[] FreePorts(int count)
    {
        var listeners = Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
        try
        {
            listeners.ForEach(l => l.Start());
            return [.. listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port)];
        }
        finally
        {
            listeners.ForEach(l => l.Dispose());
        }
    }
}
