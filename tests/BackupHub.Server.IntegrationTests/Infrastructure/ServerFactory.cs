using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>
/// Test server with its own database, data folder and web root (a fake built front).
/// In-memory by default; <see cref="StartKestrel"/> listens on real sockets for the HTTPS/HTTP tests.
/// </summary>
public sealed class ServerFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;

    private ServerFactory(string connectionString, string dataDirectory, IDictionary<string, string?> settings)
    {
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

    /// <summary>Creates a server on a fresh database. Pass <paramref name="dataDirectory"/> to simulate a restart.</summary>
    public static async Task<ServerFactory> CreateAsync(
        PostgresFixture postgres,
        IDictionary<string, string?>? settings = null,
        string? dataDirectory = null,
        string? connectionString = null)
    {
        connectionString ??= await postgres.CreateDatabaseAsync(TestContext.Current.CancellationToken);
        dataDirectory ??= Directory.CreateTempSubdirectory("bh-data-").FullName;
        var ports = FreePorts(3);
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["BackupHub:Ui:HttpsPort"] = ports[0].ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["BackupHub:Ui:HttpPort"] = ports[1].ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["BackupHub:Agents:Port"] = ports[2].ToString(System.Globalization.CultureInfo.InvariantCulture),
            // Tests sign in many times from the same address; RateLimitingTests lowers it again.
            ["BackupHub:Auth:RateLimitPermitLimit"] = "100000",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        return new ServerFactory(connectionString, dataDirectory, merged);
    }

    /// <summary>Starts the real Kestrel listeners configured by the application.</summary>
    public void StartKestrel()
    {
        UseKestrel();
        StartServer();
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
