var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

// Liveness probe used by Docker healthchecks. Exposes no information.
app.MapGet("/healthz", () => Results.Ok());

await app.RunAsync().ConfigureAwait(false);

/// <summary>Entry point marker, used by integration tests (WebApplicationFactory).</summary>
public partial class Program;
