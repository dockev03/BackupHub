using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

/// <summary>W01 (sub-step 1c): brand layers, public brand, image service (S13), administration API.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class BrandingTests(PostgresFixture postgres)
{
    private const string ScriptedSvg =
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><script>alert(document.cookie)</script><rect width=\"10\" height=\"10\"/></svg>";

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- public brand ------------------------------------------------------------------------------------------

    [Fact]
    public async Task PublicBrand_IsTheEmbeddedDefault_WithoutAnySession()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);

        using var response = await client.GetAsync("/api/v1/branding");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        var brand = await ReadAsync(response);
        brand.GetProperty("productName").GetString().Should().Be("BackupHub");
        brand.GetProperty("theme").GetProperty("accent").GetString().Should().Be("#F26A2E");
        brand.GetProperty("logos").GetProperty("light").GetString().Should().Be("logo-light.svg");
        brand.GetProperty("version").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PublicBrand_AnswersNotModified_WhenTheVersionIsUnchanged()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);
        using var first = await client.GetAsync("/api/v1/branding");
        var etag = first.Headers.ETag!.ToString();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/branding");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var second = await client.Http.SendAsync(request, Ct);

        second.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    // ---- image service (S13) -----------------------------------------------------------------------------------

    [Fact]
    public async Task DefaultSvgLogo_IsServedSandboxed_WithItsRealType()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);

        using var response = await client.GetAsync("/branding/logo-light.svg");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/svg+xml");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().StartWith("sandbox");
        response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        response.Headers.ETag.Should().NotBeNull();
    }

    [Theory]
    [InlineData("/branding/brand.json")]
    [InlineData("/branding/nope.svg")]
    [InlineData("/branding/")]
    [InlineData("/branding/..%2fappsettings.json")]
    [InlineData("/branding/sub/logo-light.svg")]
    public async Task OnlyTheImagesOfTheActiveBrand_AreReachable(string path)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);

        using var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("ConnectionStrings");
    }

    [Theory]
    [InlineData("/branding/../appsettings.json")]
    [InlineData("/branding/%2e%2e/appsettings.json")]
    [InlineData("/branding/%2e%2e/%2e%2e/etc/passwd")]
    public async Task TraversalPaths_NeverReachAFile(string path)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);

        using var response = await client.GetAsync(path);

        // The client resolves the dots before sending, so some of these end up as ordinary front routes (the SPA
        // page): what matters is that no file outside the active brand comes back.
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("ConnectionStrings").And.NotContain("root:");
        response.Content.Headers.ContentType?.MediaType.Should().NotStartWith("image/");
    }

    [Fact]
    public async Task AnUploadedSvgWithAScript_IsServedWithTheSandboxPolicy()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var upload = await PutImageAsync(admin, "light", Encoding.UTF8.GetBytes(ScriptedSvg));
        upload.StatusCode.Should().Be(HttpStatusCode.OK);

        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        var name = brand.GetProperty("logos").GetProperty("light").GetString();
        name.Should().Be("custom-light.svg");

        using var served = await admin.GetAsync($"/branding/{name}");
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        served.Content.Headers.ContentType!.MediaType.Should().Be("image/svg+xml");
        served.Headers.GetValues("Content-Security-Policy").Single().Should().Be("sandbox; default-src 'none'; style-src 'unsafe-inline'");
        served.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        (await served.Content.ReadAsStringAsync(Ct)).Should().Be(ScriptedSvg, "stored as is: it is never rendered inline, only through <img>");
    }

    // ---- administration API: access ----------------------------------------------------------------------------

    [Fact]
    public async Task AdminApi_IsClosedToAnonymous_PasswordOnly_AndViewer()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var passwordOnly = await TestUsers.CreateAsync(factory, enrolled: false);
        var viewer = await TestUsers.CreateAsync(factory, Roles.Viewer);

        using var anonymous = ApiClient.For(factory);
        await anonymous.FetchXsrfTokenAsync();
        (await AdminCallsAsync(anonymous)).Should().OnlyContain(s => s == HttpStatusCode.Unauthorized);

        using var half = ApiClient.For(factory);
        (await half.LoginAsync(passwordOnly.UserName, passwordOnly.Password)).EnsureSuccessStatusCode();
        (await AdminCallsAsync(half)).Should().OnlyContain(s => s == HttpStatusCode.Forbidden);

        using var reader = ApiClient.For(factory);
        await reader.SignInAsync(viewer);
        (await AdminCallsAsync(reader)).Should().OnlyContain(s => s == HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AdminChanges_WithoutAnAntiforgeryToken_AreRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);
        admin.Xsrf.SendToken = false;

        using var response = await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "Acme" }, Ct);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden);
        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        brand.GetProperty("productName").GetString().Should().Be("BackupHub");
    }

    // ---- administration API: texts -----------------------------------------------------------------------------

    [Fact]
    public async Task ChangingTheBrand_AppliesAtOnce_AndIsAudited_WithoutValues()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var update = await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new
        {
            productName = "Acme Backup",
            accent = "#112233",
            footer = "(c) Acme secret-footer",
        }, Ct);

        update.StatusCode.Should().Be(HttpStatusCode.OK);
        var state = await ReadAsync(update);
        state.GetProperty("sources").GetProperty("productName").GetString().Should().Be("database");
        state.GetProperty("sources").GetProperty("fontSans").GetString().Should().Be("default");

        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        brand.GetProperty("productName").GetString().Should().Be("Acme Backup");
        brand.GetProperty("theme").GetProperty("accent").GetString().Should().Be("#112233");
        brand.GetProperty("footer").GetString().Should().Be("(c) Acme secret-footer");

        var audit = await (await admin.GetAsync("/api/v1/audit?action=BrandUpdated")).Content.ReadAsStringAsync(Ct);
        audit.Should().Contain("BrandUpdated").And.Contain("productName").And.Contain("accent");
        audit.Should().NotContain("Acme Backup").And.NotContain("secret-footer", "audit lists field names, never values");
    }

    [Theory]
    [InlineData("accent", "red")]
    [InlineData("accent", "#112233; background: url(//evil)")]
    [InlineData("productName", "<img src=x onerror=alert(1)>")]
    [InlineData("productName", "")]
    [InlineData("supportLink", "javascript:alert(1)")]
    [InlineData("fontSans", "x'; } body { display:none")]
    [InlineData("radius", "999px")]
    [InlineData("nope", "x")]
    public async Task InvalidSettings_AreRefused_AndNothingChanges(string key, string value)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var response = await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new Dictionary<string, string> { [key] = value }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(response)).GetProperty("errors").TryGetProperty(key, out _).Should().BeTrue();
        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        brand.GetProperty("productName").GetString().Should().Be("BackupHub");
    }

    [Fact]
    public async Task AValueEqualToTheInheritedOne_IsNotStoredAsAnOverride()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var response = await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "BackupHub", accent = "#F26A2E" }, Ct);

        var state = await ReadAsync(response);
        state.GetProperty("overrides").EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public async Task ANullValue_ReturnsTheSettingToItsInheritedValue()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);
        (await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "Acme" }, Ct)).EnsureSuccessStatusCode();

        using var response = await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new Dictionary<string, string?> { ["productName"] = null }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(await admin.GetAsync("/api/v1/branding"))).GetProperty("productName").GetString().Should().Be("BackupHub");
    }

    // ---- administration API: images ----------------------------------------------------------------------------

    [Fact]
    public async Task AnUploadedPng_ReplacesTheDefault_ThenRemovalRestoresIt()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var upload = await PutImageAsync(admin, "icon", Png);
        upload.StatusCode.Should().Be(HttpStatusCode.OK);
        var state = await ReadAsync(upload);
        state.GetProperty("sources").GetProperty("logo.icon").GetString().Should().Be("database");
        using (var served = await admin.GetAsync("/branding/custom-icon.png"))
        {
            served.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
            (await served.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Png);
        }

        using var removal = await admin.Http.DeleteAsync(new Uri("/api/v1/admin/branding/assets/icon", UriKind.Relative), Ct);
        removal.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(removal)).GetProperty("sources").GetProperty("logo.icon").GetString().Should().Be("default");
        using var gone = await admin.GetAsync("/branding/custom-icon.png");
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ANonImage_IsRefused_WhateverItsDeclaredType_AndTheRefusalIsAudited()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var html = await PutImageAsync(admin, "dark", Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>"), "image/svg+xml");
        using var exe = await PutImageAsync(admin, "dark", "MZ\u0090\u0000"u8.ToArray(), "image/png");

        html.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        exe.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        brand.GetProperty("logos").GetProperty("dark").GetString().Should().Be("logo-dark.svg");
        (await (await admin.GetAsync("/api/v1/audit?action=BrandAssetRejected")).Content.ReadAsStringAsync(Ct)).Should().Contain("BrandAssetRejected");
    }

    [Fact]
    public async Task ADoctypeSvg_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);
        const string xxe = "<!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><svg xmlns=\"http://www.w3.org/2000/svg\">&x;</svg>";

        using var response = await PutImageAsync(admin, "light", Encoding.UTF8.GetBytes(xxe));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task ATooLargeImage_IsRefused_ByDeclaredAndByActualSize()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?> { ["BackupHub:Branding:MaxAssetBytes"] = "2048" });
        using var admin = await SignedInAdminAsync(factory);
        var big = Png.Concat(new byte[4096]).ToArray();

        using var declared = await PutImageAsync(admin, "light", big);
        using var chunked = await admin.Http.SendAsync(new HttpRequestMessage(HttpMethod.Put, "/api/v1/admin/branding/assets/light")
        {
            Content = new StreamContent(new NonSeekableStream(big)),
        }, Ct);

        declared.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        chunked.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, "a body without Content-Length cannot slip past the limit");
    }

    [Fact]
    public async Task AnUnknownSlot_IsNotFound()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);

        using var response = await PutImageAsync(admin, "0", Png);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reset_DropsEveryOverrideAndImage()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAdminAsync(factory);
        (await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "Acme" }, Ct)).EnsureSuccessStatusCode();
        (await PutImageAsync(admin, "favicon", Png)).EnsureSuccessStatusCode();

        using var reset = await admin.PostAsync("/api/v1/admin/branding/reset");

        reset.StatusCode.Should().Be(HttpStatusCode.OK);
        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        brand.GetProperty("productName").GetString().Should().Be("BackupHub");
        brand.GetProperty("logos").GetProperty("favicon").GetString().Should().Be("favicon.ico");
    }

    // ---- layers: database > mounted folder > embedded default ---------------------------------------------------

    [Fact]
    public async Task MountedFolder_OverridesTheDefault_FieldByField_AndTheDatabaseOverridesTheFolder()
    {
        var folder = Directory.CreateTempSubdirectory("bh-brand-").FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "brand.json"), """
            {
              "productName": "Folder Brand",
              "theme": { "accent": "#010203", "radius": "not-a-length" },
              "logos": { "light": "mine.png", "dark": "fake.png" }
            }
            """, Ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, "mine.png"), Png, Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "fake.png"), "<html>not an image</html>", Ct);
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?> { ["BackupHub:Branding:Directory"] = folder });
        using var admin = await SignedInAdminAsync(factory);

        var brand = await ReadAsync(await admin.GetAsync("/api/v1/branding"));
        brand.GetProperty("productName").GetString().Should().Be("Folder Brand");
        brand.GetProperty("theme").GetProperty("accent").GetString().Should().Be("#010203");
        brand.GetProperty("theme").GetProperty("radius").GetString().Should().Be("26px", "an invalid value falls back to the default");
        brand.GetProperty("logos").GetProperty("light").GetString().Should().Be("mine.png");
        brand.GetProperty("logos").GetProperty("dark").GetString().Should().Be("logo-dark.svg", "a mounted file that is not an image is ignored");
        using (var mine = await admin.GetAsync("/branding/mine.png"))
        {
            (await mine.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Png);
        }

        (await admin.GetAsync("/branding/fake.png")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetAsync("/branding/brand.json")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the folder is never browsable");

        (await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "Database Brand", accent = "#010203" }, Ct)).EnsureSuccessStatusCode();
        var overridden = await ReadAsync(await admin.GetAsync("/api/v1/admin/branding"));
        overridden.GetProperty("brand").GetProperty("productName").GetString().Should().Be("Database Brand");
        overridden.GetProperty("sources").GetProperty("productName").GetString().Should().Be("database");
        overridden.GetProperty("sources").GetProperty("accent").GetString().Should().Be("directory", "equal to the folder's value: stays inherited");
        overridden.GetProperty("sources").GetProperty("logo.light").GetString().Should().Be("directory");
    }

    [Fact]
    public async Task AMountedBrandJson_WithTraversingLogoNames_ReadsNothingOutsideTheFolder()
    {
        var parent = Directory.CreateTempSubdirectory("bh-brand-parent-").FullName;
        var folder = Directory.CreateDirectory(Path.Combine(parent, "brand")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(parent, "secret.png"), Png, Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "brand.json"), "{ \"logos\": { \"light\": \"../secret.png\", \"icon\": \"/etc/passwd\" } }", Ct);
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?> { ["BackupHub:Branding:Directory"] = folder });
        using var client = ApiClient.For(factory);

        var brand = await ReadAsync(await client.GetAsync("/api/v1/branding"));

        brand.GetProperty("logos").GetProperty("light").GetString().Should().Be("logo-light.svg");
        brand.GetProperty("logos").GetProperty("icon").GetString().Should().Be("icon.png");
    }

    // ---- consumers ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheTotpIssuer_IsTheProductName_OfTheBrand()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using (var admin = await SignedInAdminAsync(factory))
        {
            (await admin.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "Acme: Backup" }, Ct)).EnsureSuccessStatusCode();
        }

        var user = await TestUsers.CreateAsync(factory, enrolled: false);
        using var client = ApiClient.For(factory);
        (await client.LoginAsync(user.UserName, user.Password)).EnsureSuccessStatusCode();
        using var setup = await client.PostAsync("/api/v1/auth/2fa/setup");

        var uri = (await ReadAsync(setup)).GetProperty("authenticatorUri").GetString();
        uri.Should().Contain("issuer=Acme%20Backup").And.Contain("otpauth://totp/Acme%20Backup%3A");
    }

    // ---- helpers -----------------------------------------------------------------------------------------------

    private static async Task<ApiClient> SignedInAdminAsync(ServerFactory factory)
    {
        var user = await TestUsers.CreateAsync(factory);
        var client = ApiClient.For(factory);
        await client.SignInAsync(user);
        return client;
    }

    private static async Task<HttpResponseMessage> PutImageAsync(ApiClient client, string slot, byte[] data, string contentType = "application/octet-stream")
    {
        using var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return await client.Http.PutAsync(new Uri($"/api/v1/admin/branding/assets/{slot}", UriKind.Relative), content, Ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using (response)
        {
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }
    }

    private static async Task<List<HttpStatusCode>> AdminCallsAsync(ApiClient client)
    {
        var statuses = new List<HttpStatusCode>();
        using (var get = await client.GetAsync("/api/v1/admin/branding"))
        {
            statuses.Add(get.StatusCode);
        }

        using (var put = await client.Http.PutAsJsonAsync("/api/v1/admin/branding", new { productName = "X" }, Ct))
        {
            statuses.Add(put.StatusCode);
        }

        using (var upload = await PutImageAsync(client, "light", Png))
        {
            statuses.Add(upload.StatusCode);
        }

        using (var delete = await client.Http.DeleteAsync(new Uri("/api/v1/admin/branding/assets/light", UriKind.Relative), Ct))
        {
            statuses.Add(delete.StatusCode);
        }

        using (var reset = await client.PostAsync("/api/v1/admin/branding/reset"))
        {
            statuses.Add(reset.StatusCode);
        }

        return statuses;
    }

    /// <summary>A body whose length is unknown to HttpClient (sent chunked), like a client that lies or omits Content-Length.</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
