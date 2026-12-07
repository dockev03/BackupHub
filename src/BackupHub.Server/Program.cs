using BackupHub.Server.Hosting;

if (args.Contains(HealthProbe.Argument))
{
    return await HealthProbe.RunAsync(args).ConfigureAwait(false);
}

var builder = WebApplication.CreateBuilder(args);
builder.AddBackupHubServer();

var app = builder.Build();
app.UseBackupHubServer();

await app.RunAsync().ConfigureAwait(false);
return 0;

/// <summary>Entry point marker, used by integration tests (WebApplicationFactory).</summary>
public partial class Program;
