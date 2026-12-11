using BackupHub.Agent.Databases;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06d (F03, SECURITY.md S9): MongoDB, Redis and SQLite sources are checked by the agent and their commands
/// built from its own templates. The password is never an argument: on the MongoDB tools' standard input, in
/// <c>REDISCLI_AUTH</c> for Redis; SQLite has none.
/// </summary>
public sealed class MoreEnginesCommandsTests
{
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private static readonly string ContainerId = new('c', 64);
    private const string Password = "p@ss w0rd;$(reboot)";

    private static DatabaseSource Source(DbEngine engine, DbAccessMode mode = DbAccessMode.DockerContainer, params string[] databases)
    {
        var source = new DatabaseSource
        {
            InstanceId = InstanceId.ToString(),
            Engine = engine,
            Mode = mode,
            ContainerId = mode == DbAccessMode.DockerContainer ? ContainerId : string.Empty,
            Host = mode == DbAccessMode.Remote ? "db.example.org" : string.Empty,
        };
        source.Databases.Add(databases);
        return source;
    }

    private static DatabaseSource Sqlite(string path = "/srv/app/app.db")
    {
        var source = Source(DbEngine.Sqlite, DbAccessMode.Local);
        source.FilePath = path;
        return source;
    }

    private static DatabaseTarget Target(DatabaseSource source)
    {
        var target = DatabaseTarget.TryCreate(source, out var error);
        target.Should().NotBeNull(error);
        return target!;
    }

    private static string Refusal(DatabaseSource source)
    {
        DatabaseTarget.TryCreate(source, out var error).Should().BeNull();
        error.Should().NotBeEmpty();
        return error;
    }

    [Fact]
    public void MongoDb_InAContainer_DumpsAnArchive_WithThePasswordOnTheInputOnly()
    {
        var target = Target(Source(DbEngine.Mongodb));
        var credentials = new DatabaseCredentials("root", Password);

        var command = DumpCommands.Command(target, DatabaseTool.MongoDump, DumpCommands.DumpArguments(target, credentials, "shop"), credentials.Password, "/usr/bin/docker");

        command.Arguments.Should().Equal(
            "exec", "--interactive", ContainerId, "mongodump", "--username=root", "--authenticationDatabase=admin", "--quiet", "--archive", "--db=shop");
        command.Input.Should().Be(Password + "\n");
        command.Environment.Should().BeEmpty();
        command.Arguments.Should().NotContain(a => a.Contains(Password, StringComparison.Ordinal));
        command.ToString().Should().NotContain(Password);
    }

    [Fact]
    public void MongoDb_WithoutPassword_NeitherAuthenticatesNorReadsItsInput()
    {
        var target = Target(Source(DbEngine.Mongodb, DbAccessMode.Local));

        var command = DumpCommands.Command(target, DatabaseTool.MongoDump, DumpCommands.DumpArguments(target, new DatabaseCredentials("root", null), "shop"), null, "/usr/bin/mongodump");

        command.Arguments.Should().Equal("--quiet", "--archive", "--db=shop");
        command.Input.Should().BeNull();
    }

    [Fact]
    public void MongoDb_Remote_IsReachedByHostAndPort_AndListsItsDatabases_WithAFixedScript()
    {
        var source = Source(DbEngine.Mongodb, DbAccessMode.Remote);
        source.Port = 27018;
        var target = Target(source);
        var credentials = new DatabaseCredentials("backup", Password);

        DumpCommands.DumpArguments(target, credentials, "shop").Should().StartWith(["--host=db.example.org", "--port=27018"]);
        DumpCommands.ListArguments(target, credentials).Should().Equal(
            "--host=db.example.org", "--port=27018", "--username=backup", "--authenticationDatabase=admin", "--quiet", "--norc", "--eval", DumpCommands.MongoListScript);
        DumpCommands.HostTools(target).Should().Equal(DatabaseTool.MongoDump, DatabaseTool.MongoShell);
    }

    [Fact]
    public void MongoDb_Listing_LeavesOutSystemDatabases_AndNamesWithADollar()
    {
        var names = DumpCommands.SelectListed(DbEngine.Mongodb, ["admin", "config", "local", "shop", "cr$m", "crm"], out var skipped);

        names.Should().Equal("shop", "crm");
        skipped.Should().Be(1);
        Refusal(Source(DbEngine.Mongodb, DbAccessMode.DockerContainer, "cr$m")).Should().Contain("valid database names");
    }

    [Fact]
    public void Redis_DumpsItsRdbFile_WithThePasswordInTheEnvironmentOnly()
    {
        var target = Target(Source(DbEngine.Redis));
        var credentials = new DatabaseCredentials(DumpCommands.RedisDefaultUser, Password);

        var command = DumpCommands.Command(target, DatabaseTool.RedisCli, DumpCommands.DumpArguments(target, credentials, "_all"), credentials.Password, "/usr/bin/docker");

        command.Arguments.Should().Equal("exec", "--env", "REDISCLI_AUTH", ContainerId, "redis-cli", "--rdb", "-");
        command.Environment.Should().Equal(new Dictionary<string, string> { ["REDISCLI_AUTH"] = Password });
        command.Input.Should().BeNull();
    }

    [Fact]
    public void Redis_WithANamedUser_PassesItsName_AndRemoteHostAndPort()
    {
        var source = Source(DbEngine.Redis, DbAccessMode.Remote);
        source.Port = 6380;
        var target = Target(source);

        DumpCommands.DumpArguments(target, new DatabaseCredentials("backup", Password), "_all").Should().Equal(
            "-h", "db.example.org", "-p", "6380", "--user", "backup", "--rdb", "-");
        DumpCommands.HostTools(target).Should().Equal(DatabaseTool.RedisCli);
    }

    [Fact]
    public void Redis_IsSavedWhole_AndRefusesAListOfDatabases()
    {
        var target = Target(Source(DbEngine.Redis));

        target.NamedDatabases.Should().Equal("_all");
        DumpCommands.FileName(target, "_all").Should().Be($"redis/{InstanceId:D}/_all.rdb");
        Refusal(Source(DbEngine.Redis, DbAccessMode.DockerContainer, "0")).Should().Contain("saved whole");
    }

    [Fact]
    public void Sqlite_CopiesItsFile_WithTheOnlineBackupApi()
    {
        var target = Target(Sqlite());

        target.FilePath.Should().Be("/srv/app/app.db");
        target.NamedDatabases.Should().Equal("main");
        DumpCommands.SqliteBackupArguments(target, "/var/lib/agent/dumps/sqlite-1.db").Should().Equal(
            "-batch", "-bail", "/srv/app/app.db", ".backup '/var/lib/agent/dumps/sqlite-1.db'");
        DumpCommands.FileName(target, "main").Should().Be($"sqlite/{InstanceId:D}/main.sqlite");
        DumpCommands.HostTools(target).Should().Equal(DatabaseTool.Sqlite3);
    }

    [Fact]
    public void Sqlite_RefusesACopyPathItCannotQuote()
    {
        var target = Target(Sqlite());

        var quoted = () => DumpCommands.SqliteBackupArguments(target, "/tmp/it's.db");

        quoted.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("app.db")]
    [InlineData("../etc/shadow")]
    [InlineData("/srv/../etc/shadow")]
    [InlineData("/srv/./app.db")]
    [InlineData("/srv/app.db/")]
    [InlineData("/srv/a\nb.db")]
    [InlineData("")]
    [InlineData("file:/srv/app.db")]
    public void Sqlite_RefusesAPathThatIsNotPlainAndAbsolute(string path)
    {
        Refusal(Sqlite(path)).Should().Contain("absolute path");
    }

    [Fact]
    public void Sqlite_AcceptsAWindowsPath()
    {
        Target(Sqlite(@"C:\data\app.db")).FilePath.Should().Be(@"C:\data\app.db");
    }

    public static TheoryData<string> BrokenSqliteSources => new() { "container", "remote", "port", "user", "password", "databases" };

    [Theory]
    [MemberData(nameof(BrokenSqliteSources))]
    public void Sqlite_IsAFileOfThisHost_AndNothingElse(string broken)
    {
        var source = Sqlite();
        switch (broken)
        {
            case "container":
                source.Mode = DbAccessMode.DockerContainer;
                source.ContainerId = ContainerId;
                break;
            case "remote":
                source.Mode = DbAccessMode.Remote;
                source.Host = "db.example.org";
                break;
            case "port":
                source.Port = 1;
                break;
            case "user":
                source.Username = "app";
                break;
            case "password":
                source.HasPassword = true;
                break;
            default:
                source.Databases.Add("main");
                break;
        }

        Refusal(source);
    }

    [Fact]
    public void AFilePath_IsRefused_ForAnotherEngine()
    {
        var source = Source(DbEngine.Postgresql);
        source.FilePath = "/srv/app.db";

        Refusal(source).Should().Contain("SQLite only");
    }
}
