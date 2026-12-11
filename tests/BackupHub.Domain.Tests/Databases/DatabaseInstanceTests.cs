using BackupHub.Domain.Databases;

namespace BackupHub.Domain.Tests.Databases;

/// <summary>Sub-step 06a-3 (F01): the instance's settings follow the rules of its mode (SECURITY.md S9).</summary>
public sealed class DatabaseInstanceTests
{
    private static readonly string ContainerId = new('a', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    private static DatabaseInstanceInput Docker(bool fromContainer = true) =>
        new("shop-db", "postgresql", "dockerContainer", ContainerId, "shop", Port: 5432, CredentialsFromContainer: fromContainer);

    private static DatabaseInstanceSettings Valid(DatabaseInstanceInput input, bool hasStoredPassword = false)
    {
        DatabaseInstanceSettings.TryCreate(input, hasStoredPassword, out var settings, out var errors).Should().BeTrue(string.Join(", ", errors.Keys));
        return settings!;
    }

    private static Dictionary<string, string[]> Errors(DatabaseInstanceInput input, bool hasStoredPassword = false)
    {
        DatabaseInstanceSettings.TryCreate(input, hasStoredPassword, out var settings, out var errors).Should().BeFalse();
        settings.Should().BeNull();
        return errors;
    }

    [Fact]
    public void AContainerInstance_IsAccepted_WithItsNameTrimmed()
    {
        var settings = Valid(Docker() with { Name = "  shop-db  " });

        settings.Name.Should().Be("shop-db");
        settings.Engine.Should().Be(DatabaseEngine.PostgreSql);
        settings.Mode.Should().Be(DatabaseAccessMode.DockerContainer);
        settings.ContainerId.Should().Be(ContainerId);
        settings.CredentialsFromContainer.Should().BeTrue();
    }

    [Fact]
    public void ALocalInstance_WithAUserAndPassword_IsAccepted()
    {
        var settings = Valid(new DatabaseInstanceInput("local", "mariadb", "local", Username: "backup", Password: "s3cret"));

        settings.Mode.Should().Be(DatabaseAccessMode.Local);
        settings.Host.Should().BeNull();
        settings.Username.Should().Be("backup");
    }

    [Theory]
    [InlineData("db.example.org")]
    [InlineData("10.0.0.5")]
    [InlineData("fd00::5")]
    public void ARemoteInstance_NeedsAHostOrAnAddress(string host)
    {
        Valid(new DatabaseInstanceInput("remote", "mysql", "remote", Host: host, Port: 3306)).Host.Should().Be(host);
    }

    [Theory]
    [InlineData("mongodb", DatabaseEngine.MongoDb)]
    [InlineData("redis", DatabaseEngine.Redis)]
    public void MongoDbAndRedis_AreAccepted_InAContainer(string engine, DatabaseEngine expected)
    {
        Valid(Docker() with { Engine = engine }).Engine.Should().Be(expected);
    }

    [Fact]
    public void Redis_MayStoreAPasswordWithoutAUser_UnlikeTheOthers()
    {
        Valid(new DatabaseInstanceInput("cache", "redis", "local", Password: "s3cret")).Username.Should().BeNull();
        Errors(new DatabaseInstanceInput("docs", "mongodb", "local", Password: "s3cret")).Should().ContainKey("username");
    }

    [Theory]
    [InlineData("/srv/app/app.db")]
    [InlineData(@"C:\data\app.db")]
    [InlineData("D:/data/app.db")]
    public void ASqliteInstance_IsAFileOfTheAgent_InLocalMode(string path)
    {
        var settings = Valid(new DatabaseInstanceInput("app", "sqlite", "local", FilePath: path));

        settings.Engine.Should().Be(DatabaseEngine.Sqlite);
        settings.FilePath.Should().Be(path);
    }

    [Theory]
    [InlineData("app.db")]
    [InlineData("/srv/../etc/shadow")]
    [InlineData("/srv/./app.db")]
    [InlineData("/srv/app/")]
    [InlineData("/srv/a\nb")]
    [InlineData("file:/srv/app.db")]
    [InlineData(@"\\server\share\app.db")]
    [InlineData(null)]
    public void ASqlitePath_MustBePlainAndAbsolute(string? path)
    {
        Errors(new DatabaseInstanceInput("app", "sqlite", "local", FilePath: path)).Should().ContainKey("filePath");
    }

    [Fact]
    public void ASqliteInstance_HasNothingOfAServer()
    {
        Errors(new DatabaseInstanceInput("app", "sqlite", "dockerContainer", ContainerId, FilePath: "/srv/app.db")).Should().ContainKey("mode");
        Errors(new DatabaseInstanceInput("app", "sqlite", "local", Port: 1, FilePath: "/srv/app.db")).Should().ContainKey("port");
        Errors(new DatabaseInstanceInput("app", "sqlite", "local", Username: "app", FilePath: "/srv/app.db")).Should().ContainKey("username");
        Errors(new DatabaseInstanceInput("app", "sqlite", "local", Password: "x", FilePath: "/srv/app.db")).Should().ContainKey("password");
    }

    [Fact]
    public void AFilePath_IsOnlyForSqlite()
    {
        Errors(new DatabaseInstanceInput("db", "postgresql", "local", FilePath: "/srv/app.db")).Should().ContainKey("filePath");
    }

    [Fact]
    public void RedisAndSqlite_AreSavedWhole_AndRestoredByHand()
    {
        DatabaseNames.IsSavedWhole(DatabaseEngine.Redis).Should().BeTrue();
        DatabaseNames.IsSavedWhole(DatabaseEngine.Sqlite).Should().BeTrue();
        DatabaseNames.IsSavedWhole(DatabaseEngine.MongoDb).Should().BeFalse();
        DatabaseNames.CanRestore(DatabaseEngine.MongoDb).Should().BeTrue();
        DatabaseNames.CanRestore(DatabaseEngine.Redis).Should().BeFalse();
        DatabaseNames.CanRestore(DatabaseEngine.Sqlite).Should().BeFalse();
    }

    [Fact]
    public void TheInstance_KeepsItsFilePath()
    {
        var instance = DatabaseInstance.Create(Guid.NewGuid(), Guid.NewGuid(), Valid(new DatabaseInstanceInput("app", "sqlite", "local", FilePath: "/srv/app.db")), null, Now);

        instance.FilePath.Should().Be("/srv/app.db");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("oracle")]
    [InlineData("PostgreSQL ")]
    public void AnUnknownEngine_IsRefused(string? engine)
    {
        Errors(Docker() with { Engine = engine }).Should().ContainKey("engine");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AContainerInstance_NeedsAFullContainerId(string? containerId)
    {
        Errors(Docker() with { ContainerId = containerId }).Should().ContainKey("containerId");
    }

    [Fact]
    public void FieldsOfAnotherMode_AreRefused()
    {
        var errors = Errors(new DatabaseInstanceInput("x", "mysql", "local", ContainerId, "shop", Host: "db", CredentialsFromContainer: true));

        errors.Keys.Should().Contain(["containerId", "composeProject", "host", "credentialsFromContainer"]);
    }

    [Theory]
    [InlineData("db; rm -rf /")]
    [InlineData("-oProxyCommand=x")]
    [InlineData("$(reboot)")]
    [InlineData("")]
    public void AMaliciousHost_IsRefused(string host)
    {
        Errors(new DatabaseInstanceInput("remote", "mysql", "remote", Host: host)).Should().ContainKey("host");
    }

    [Theory]
    [InlineData("--all-databases")]
    [InlineData("root;drop")]
    [InlineData("a b")]
    [InlineData(".hidden")]
    public void AMaliciousUser_IsRefused(string user)
    {
        Errors(new DatabaseInstanceInput("x", "mysql", "local", Username: user)).Should().ContainKey("username");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void APortOutOfRange_IsRefused(int port)
    {
        Errors(Docker() with { Port = port }).Should().ContainKey("port");
    }

    [Fact]
    public void APassword_WithTheContainersCredentials_IsRefused()
    {
        Errors(Docker() with { Username = "app", Password = "x" }).Should().ContainKey("password");
    }

    [Fact]
    public void AStoredPassword_NeedsItsUser()
    {
        Errors(new DatabaseInstanceInput("x", "mysql", "local", Password: "x")).Should().ContainKey("username");
        Errors(new DatabaseInstanceInput("x", "mysql", "local"), hasStoredPassword: true).Should().ContainKey("username");
        Valid(new DatabaseInstanceInput("x", "mysql", "local", RemovePassword: true), hasStoredPassword: true);
    }

    [Fact]
    public void ANewPasswordAndItsRemoval_AreExclusive()
    {
        Errors(new DatabaseInstanceInput("x", "mysql", "local", Username: "u", Password: "x", RemovePassword: true)).Should().ContainKey("password");
    }

    [Fact]
    public void APasswordWithANul_IsRefused()
    {
        Errors(new DatabaseInstanceInput("x", "mysql", "local", Username: "u", Password: "a\0b")).Should().ContainKey("password");
    }

    [Fact]
    public void Update_KeepsThePassword_UnlessReplacedOrRemoved_AndCountsRevisions()
    {
        var instance = DatabaseInstance.Create(Guid.NewGuid(), Guid.NewGuid(), Valid(new DatabaseInstanceInput("x", "mysql", "local", Username: "u", Password: "p")), "enc-1", Now);
        instance.Revision.Should().Be(1);
        instance.HasStoredPassword.Should().BeTrue();

        var same = Valid(new DatabaseInstanceInput("x", "mysql", "local", Username: "u"), hasStoredPassword: true);
        instance.Update(same, encryptedPassword: null, removePassword: false, Now);
        instance.EncryptedPassword.Should().Be("enc-1");

        instance.Update(same, "enc-2", removePassword: false, Now);
        instance.EncryptedPassword.Should().Be("enc-2");

        instance.Update(same, null, removePassword: true, Now);
        instance.HasStoredPassword.Should().BeFalse();
        instance.Revision.Should().Be(4);
    }

    [Fact]
    public void SwitchingToTheContainersCredentials_DropsTheStoredPassword()
    {
        var instance = DatabaseInstance.Create(Guid.NewGuid(), Guid.NewGuid(), Valid(Docker(fromContainer: false) with { Username = "u", Password = "p" }), "enc", Now);

        instance.Update(Valid(Docker(), hasStoredPassword: true), null, removePassword: false, Now);

        instance.HasStoredPassword.Should().BeFalse();
        instance.CredentialsFromContainer.Should().BeTrue();
    }
}
