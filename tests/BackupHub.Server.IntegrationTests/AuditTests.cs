using System.Net;
using System.Net.Http.Json;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BackupHub.Server.IntegrationTests;

/// <summary>SECURITY.md S7 and S18: audited sign-in events, append-only log, client IP behind trusted proxies only.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AuditTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SignInEvents_AreRecorded()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        using (var wrong = await client.LoginAsync(user.UserName, "wrong password!"))
        using (var unknown = await client.LoginAsync("nobody", "wrong password!"))
        {
        }

        using (var login = await client.LoginAsync(user.UserName, user.Password))
        using (var badTotp = await client.TotpAsync(Totp.WrongCode(user.AuthenticatorKey!)))
        using (var totp = await client.TotpAsync(Totp.Code(user.AuthenticatorKey!)))
        using (var logout = await client.PostAsync("/api/v1/auth/logout"))
        {
        }

        var entries = await EntriesAsync(factory);
        entries.Select(e => (e.Action, e.Success, e.Target)).Should().Equal(
            (AuditAction.LoginFailed, false, user.UserName),
            (AuditAction.LoginFailed, false, "nobody"),
            (AuditAction.LoginFailed, false, user.UserName),
            (AuditAction.LoginSucceeded, true, user.UserName),
            (AuditAction.Logout, true, user.UserName));
        entries[0].UserId.Should().Be(user.Id);
        entries[1].UserId.Should().BeNull();
        entries[0].GetDetails().Should().Contain("stage", "password");
        entries[2].GetDetails().Should().Contain("stage", "totp");
        entries[3].GetDetails().Should().Contain("method", "totp");
        entries.Should().OnlyContain(e => e.Details == null || !e.Details.Contains(user.Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SetupAndEnrolment_AreRecorded()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);
        using (var status = await client.GetAsync("/api/v1/setup/status"))
        {
        }

        var message = factory.Logs.Messages.Single(m => m.Contains("Initial setup token", StringComparison.Ordinal));
        var token = message[(message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..];
        using (var bad = await client.PostAsync("/api/v1/setup/token", new { token = "nope" }))
        using (var admin = await client.PostAsync("/api/v1/setup/admin", new { token, userName = "admin", password = TestUsers.DefaultPassword }))
        using (var setup = await client.PostAsync("/api/v1/auth/2fa/setup"))
        {
            var key = (await setup.Content.ReadFromJsonAsync<SetupBody>(Ct))!.SharedKey;
            using var verify = await client.PostAsync("/api/v1/auth/2fa/verify", new { code = Totp.Code(key) });
            using var regenerate = await client.PostAsync("/api/v1/auth/2fa/recovery-codes");
        }

        var entries = await EntriesAsync(factory);
        entries.Select(e => e.Action).Should().Equal(
            AuditAction.SetupTokenRejected,
            AuditAction.SetupCompleted,
            AuditAction.TwoFactorEnabled,
            AuditAction.RecoveryCodesRegenerated);
        entries.Skip(1).Should().OnlyContain(e => e.Target == "admin" && e.UserId != null);
        entries.Should().OnlyContain(e => e.Details == null || !e.Details.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Entries_CannotBeUpdatedNorDeleted()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using (var wrong = await client.LoginAsync(user.UserName, "wrong password!"))
        {
        }

        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync(Ct);
        foreach (var sql in new[] { "UPDATE \"AuditEntries\" SET \"Success\" = true", "DELETE FROM \"AuditEntries\"", "TRUNCATE \"AuditEntries\"" })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            var act = () => command.ExecuteNonQueryAsync(Ct);
            (await act.Should().ThrowAsync<PostgresException>(sql)).Which.MessageText.Should().Contain("append-only");
        }

        (await EntriesAsync(factory)).Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Api_IsPaginatedNewestFirst_AndFiltered()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        for (var i = 0; i < 3; i++)
        {
            using var wrong = await client.LoginAsync(user.UserName, "wrong password!");
        }

        await client.SignInAsync(user);

        using var firstPage = await client.GetAsync("/api/v1/audit?page=1&pageSize=2");
        firstPage.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await firstPage.Content.ReadFromJsonAsync<PageBody>(Ct);
        page!.TotalCount.Should().Be(4);
        page.Items.Should().HaveCount(2);
        page.Items[0].Action.Should().Be("LoginSucceeded");
        page.Items[0].UserName.Should().Be(user.UserName);
        page.Items.Should().BeInDescendingOrder(e => e.Timestamp);

        using var failed = await client.GetAsync("/api/v1/audit?action=LoginFailed&success=false&pageSize=10");
        var failedPage = await failed.Content.ReadFromJsonAsync<PageBody>(Ct);
        failedPage!.TotalCount.Should().Be(3);
        failedPage.Items.Should().OnlyContain(e => e.Action == "LoginFailed" && !e.Success);

        using var future = await client.GetAsync($"/api/v1/audit?from={DateTimeOffset.UtcNow.AddHours(1):O}".Replace("+", "%2B", StringComparison.Ordinal));
        (await future.Content.ReadFromJsonAsync<PageBody>(Ct))!.TotalCount.Should().Be(0);

        foreach (var invalid in new[] { "pageSize=0", "pageSize=1000", "page=-1", "action=Nope", "action=1", "success=maybe", "from=yesterday" })
        {
            using var response = await client.GetAsync($"/api/v1/audit?{invalid}");
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, invalid);
        }
    }

    [Fact]
    public async Task PlainHttpStartup_IsRecorded()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
        });
        using var client = factory.CreateClient();

        (await EntriesAsync(factory)).Should().ContainSingle()
            .Which.Should().Match<AuditEntry>(e => e.Action == AuditAction.InsecureHttpStartup && e.Success && e.UserId == null);
    }

    [Fact]
    public async Task HttpsStartup_RecordsNothing()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        (await EntriesAsync(factory)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("127.0.0.1", "203.0.113.7")]
    [InlineData("", "127.0.0.1")]
    [InlineData("10.9.9.9", "127.0.0.1")]
    public async Task SourceIp_IsTheForwardedOne_OnlyBehindATrustedProxy(string trustedProxies, string expectedIp)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
            ["BackupHub:TrustedProxies"] = trustedProxies,
        });
        factory.StartKestrel();
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        client.Http.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7");

        using var login = await client.LoginAsync(user.UserName, "wrong password!");
        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await EntriesAsync(factory)).Single(e => e.Action == AuditAction.LoginFailed).SourceIp.Should().Be(expectedIp);
    }

    private static async Task<List<AuditEntry>> EntriesAsync(ServerFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().ToListAsync(Ct);
        return entries.OrderBy(e => e.Timestamp).ThenBy(e => e.Id).ToList();
    }

    private sealed record SetupBody(string SharedKey);

    private sealed record PageBody(IReadOnlyList<EntryBody> Items, int Page, int PageSize, int TotalCount);

    private sealed record EntryBody(DateTimeOffset Timestamp, string? UserName, string Action, bool Success);
}
