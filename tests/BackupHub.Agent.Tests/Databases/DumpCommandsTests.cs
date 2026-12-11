using BackupHub.Agent.Databases;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06a-3 (F01, SECURITY.md S9): the agent checks every parameter of a database source and builds the dump
/// commands from its own templates; the password is never an argument.
/// </summary>
public sealed class DumpCommandsTests
{
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private static readonly string ContainerId = new('c', 64);
    private const string Password = "p@ss w0rd;$(reboot)";

    private static DatabaseSource Source(DbEngine engine = DbEngine.Mariadb, DbAccessMode mode = DbAccessMode.DockerContainer, params string[] databases)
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
    public void AValidSource_KeepsItsParameters_WithoutDuplicates()
    {
        var target = Target(Source(DbEngine.Postgresql, DbAccessMode.DockerContainer, "shop", "shop", "crm"));

        target.InstanceId.Should().Be(InstanceId);
        target.ContainerId.Should().Be(ContainerId);
        target.Databases.Should().Equal("shop", "crm");
        target.EngineName.Should().Be("postgresql");
    }

    [Theory]
    [InlineData("--all-databases")]
    [InlineData("-e")]
    [InlineData("shop;drop")]
    [InlineData("host=evil")]
    [InlineData("_globals")]
    [InlineData("a b")]
    [InlineData("")]
    public void AMaliciousDatabaseName_IsRefused_WithoutBeingEchoed(string name)
    {
        var error = Refusal(Source(databases: name));

        if (name.Length > 2)
        {
            error.Should().NotContain(name);
        }
    }

    [Theory]
    [InlineData(DbEngine.Mongodb)]
    [InlineData(DbEngine.Redis)]
    public void AnEngineOfALaterSubStep_IsRefused(DbEngine engine)
    {
        Refusal(Source(engine)).Should().Contain("update the agent");
    }

    [Fact]
    public void AnInstanceMissingOnTheServer_IsRefused_WithAClearMessage()
    {
        Refusal(new DatabaseSource { InstanceId = InstanceId.ToString() }).Should().Contain("no longer exists");
    }

    public static TheoryData<string> BrokenSources => new() { "id", "container", "host-in-docker", "remote-host", "container-in-local", "port", "user", "both-credentials", "too-many" };

    [Theory]
    [MemberData(nameof(BrokenSources))]
    public void ASourceBreakingTheRules_IsRefused(string broken)
    {
        var source = Source();
        switch (broken)
        {
            case "id": source.InstanceId = "not-a-guid"; break;
            case "container": source.ContainerId = "abc"; break;
            case "host-in-docker": source.Host = "db"; break;
            case "remote-host": source = Source(mode: DbAccessMode.Remote); source.Host = "-oProxyCommand=x"; break;
            case "container-in-local": source = Source(mode: DbAccessMode.Local); source.ContainerId = ContainerId; break;
            case "port": source.Port = 70000; break;
            case "user": source.Username = "--user=root"; break;
            case "both-credentials": source.CredentialsFromContainer = true; source.HasPassword = true; break;
            case "too-many": source.Databases.Add(Enumerable.Range(0, 65).Select(i => $"db{i}")); break;
        }

        Refusal(source);
    }

    [Fact]
    public void InAContainer_TheClientOfTheImageRuns_ThroughDockerExec_WithThePasswordInTheEnvironmentOnly()
    {
        var target = Target(Source(DbEngine.Mariadb));
        var credentials = new DatabaseCredentials("app", Password);

        var command = DumpCommands.Command(target, DatabaseTool.MariaDbDump, DumpCommands.DumpArguments(target, credentials, "shop"), credentials.Password, "/usr/bin/docker");

        command.Executable.Should().Be("/usr/bin/docker");
        command.Arguments.Should().Equal(
            "exec", "--env", "MYSQL_PWD", ContainerId, "mariadb-dump", "--user=app",
            "--single-transaction", "--routines", "--triggers", "--events", "--no-tablespaces", "shop");
        command.Environment.Should().Equal(new Dictionary<string, string> { ["MYSQL_PWD"] = Password });
        command.Arguments.Should().NotContain(a => a.Contains(Password, StringComparison.Ordinal));
        command.ToString().Should().NotContain(Password);
    }

    [Fact]
    public void MySql_DoesNotRewriteTheGtidHistory()
    {
        var target = Target(Source(DbEngine.Mysql));

        DumpCommands.DumpArguments(target, new DatabaseCredentials("root", null), "shop").Should().Contain("--set-gtid-purged=OFF");
    }

    [Fact]
    public void PostgreSql_DumpsInCustomFormat_AndItsRoles_WithAFallbackWithoutPasswords()
    {
        var target = Target(Source(DbEngine.Postgresql));
        var credentials = new DatabaseCredentials("postgres", Password);

        DumpCommands.DumpArguments(target, credentials, "shop").Should().Equal("--username=postgres", "--no-password", "--format=custom", "--dbname=shop");
        DumpCommands.GlobalsArguments(target, credentials, withoutPasswords: false).Should().Equal("--username=postgres", "--no-password", "--globals-only");
        DumpCommands.GlobalsArguments(target, credentials, withoutPasswords: true).Should().EndWith("--no-role-passwords");
        DumpCommands.PasswordVariable(DbEngine.Postgresql).Should().Be("PGPASSWORD");
    }

    [Fact]
    public void ARemoteInstance_IsReachedByHostAndPort()
    {
        var source = Source(DbEngine.Mysql, DbAccessMode.Remote);
        source.Port = 3307;
        var target = Target(source);

        var command = DumpCommands.Command(target, DatabaseTool.MySqlDump, DumpCommands.DumpArguments(target, new DatabaseCredentials("backup", Password), "shop"), Password, "/usr/bin/mysqldump");

        command.Executable.Should().Be("/usr/bin/mysqldump");
        command.Arguments.Should().StartWith(["--user=backup", "--host=db.example.org", "--port=3307", "--protocol=TCP"]);
        command.Environment["MYSQL_PWD"].Should().Be(Password);
    }

    [Fact]
    public void ALocalInstance_UsesTheSocket_UnlessAPortIsSet()
    {
        var local = Target(Source(DbEngine.Postgresql, DbAccessMode.Local));
        DumpCommands.DumpArguments(local, new DatabaseCredentials("postgres", null), "shop").Should().NotContain(a => a.StartsWith("--host", StringComparison.Ordinal));

        var source = Source(DbEngine.Postgresql, DbAccessMode.Local);
        source.Port = 5433;
        DumpCommands.DumpArguments(Target(source), new DatabaseCredentials("postgres", null), "shop").Should().Contain(["--host=127.0.0.1", "--port=5433"]);
    }

    [Fact]
    public void WithoutPassword_NoVariableIsPassed()
    {
        var target = Target(Source(DbEngine.Mariadb));

        var command = DumpCommands.Command(target, DatabaseTool.MariaDbDump, ["--user=root", "shop"], null, "/usr/bin/docker");

        command.Arguments.Should().NotContain("--env");
        command.Environment.Should().BeEmpty();
    }

    [Fact]
    public void Listing_LeavesOutSystemDatabases_AndSkipsUnsafeNames()
    {
        var names = DumpCommands.SelectListed(DbEngine.Mariadb, ["information_schema", "mysql", "performance_schema", "sys", "shop", "crm", "bad name", "-x", "shop", ""], out var skipped);

        names.Should().Equal("shop", "crm");
        skipped.Should().Be(2);
    }

    [Fact]
    public void SnapshotNamesAndTags_FollowTheConvention()
    {
        var target = Target(Source(DbEngine.Postgresql));

        DumpCommands.FileName(target, "shop").Should().Be($"postgresql/{InstanceId:D}/shop.dump");
        DumpCommands.FileName(target, DumpCommands.GlobalsName).Should().Be($"postgresql/{InstanceId:D}/_globals.sql");
        DumpCommands.FileName(Target(Source(DbEngine.Mariadb)), "shop").Should().Be($"mariadb/{InstanceId:D}/shop.sql");
        DumpCommands.DatabaseTag(InstanceId, "shop").Should().Be($"bh-db:{InstanceId:D}/shop");
    }
}
