using BackupHub.Agent.Databases;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06b (F22, S9, S10): the agent checks a RestoreDatabase request before any secret, and builds every command
/// itself from a closed set of templates. Names never carry a quote or a backtick; the password is never an argument.
/// </summary>
public sealed class RestoreCommandsTests
{
    private static readonly Guid RestoreId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000e1");
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid SourceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private static readonly Guid OtherId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000dc");
    private static readonly DatabaseCredentials Credentials = new("restorer", "pw-Secret-1");

    internal static RestoreDatabase Message(DbEngine engine = DbEngine.Mariadb, Guid? targetId = null, string target = "shop_restore_20261211", bool overwrite = false, string snapshot = "latest")
    {
        return new RestoreDatabase
        {
            RestoreId = RestoreId.ToString(),
            JobId = JobId.ToString(),
            SourceInstanceId = SourceId.ToString(),
            Database = "shop",
            Snapshot = snapshot,
            Target = new DatabaseSource
            {
                InstanceId = (targetId ?? SourceId).ToString(),
                Engine = engine,
                Mode = DbAccessMode.Local,
                Username = "restorer",
                HasPassword = true,
            },
            TargetDatabase = target,
            Overwrite = overwrite,
        };
    }

    private static DatabaseRestoreRequest Request(RestoreDatabase message) =>
        DatabaseRestoreRequest.TryCreate(message, out var error) ?? throw new InvalidOperationException(error);

    [Fact]
    public void AValidRequest_IsAccepted()
    {
        var request = Request(Message());

        request.RestoreId.Should().Be(RestoreId);
        request.SourceFile.Should().Be($"mariadb/{SourceId:D}/shop.sql");
        request.IsSourceItself.Should().BeFalse();
    }

    [Theory]
    [InlineData("shop`; DROP DATABASE x", "target database")]
    [InlineData("shop\"x", "target database")]
    [InlineData("-shop", "target database")]
    [InlineData("", "target database")]
    public void AnUnsafeTargetName_IsRefused(string target, string expected)
    {
        DatabaseRestoreRequest.TryCreate(Message(target: target), out var error).Should().BeNull();
        error.Should().Contain(expected);
    }

    [Theory]
    [InlineData("LATEST")]
    [InlineData("abc")]
    [InlineData("ABCDEF12")]
    [InlineData("--tag=x")]
    [InlineData("1234567g")]
    public void AnInvalidSnapshot_IsRefused(string snapshot)
    {
        DatabaseRestoreRequest.TryCreate(Message(snapshot: snapshot), out var error).Should().BeNull();
        error.Should().Contain("snapshot");
    }

    [Fact]
    public void TheSourceItself_WithoutOverwrite_IsRefused()
    {
        DatabaseRestoreRequest.TryCreate(Message(target: "shop"), out var error).Should().BeNull();
        error.Should().Contain("overwrite");
        DatabaseRestoreRequest.TryCreate(Message(target: "shop", overwrite: true), out _).Should().NotBeNull();
    }

    [Fact]
    public void ATargetWithAListOfDatabases_IsRefused()
    {
        var message = Message();
        message.Target.Databases.Add("other");

        DatabaseRestoreRequest.TryCreate(message, out var error).Should().BeNull();
        error.Should().Contain("without a list");
    }

    [Fact]
    public void MissingIds_AreRefused()
    {
        var message = Message();
        message.RestoreId = Guid.Empty.ToString();

        DatabaseRestoreRequest.TryCreate(message, out _).Should().BeNull();
    }

    [Fact]
    public void ResticDump_OfTheLatest_FiltersOnTheDatabaseTag()
    {
        var arguments = RestoreCommands.ResticDumpArguments(Request(Message()), "rclone:r:x", "/opt/rclone");

        arguments.Should().Equal(
            "-r", "rclone:r:x", "-o", "rclone.program=/opt/rclone", "dump", "--tag", $"bh-db:{SourceId:D}/shop", "--", "latest", $"/mariadb/{SourceId:D}/shop.sql");
    }

    [Fact]
    public void ResticDump_OfASnapshotId_HasNoTag()
    {
        var arguments = RestoreCommands.ResticDumpArguments(Request(Message(DbEngine.Postgresql, snapshot: "0a1b2c3d")), "rclone:r:x", "/opt/rclone");

        arguments.Should().NotContain("--tag");
        arguments.TakeLast(2).Should().Equal("0a1b2c3d", $"/postgresql/{SourceId:D}/shop.dump");
    }

    [Fact]
    public void MariaDb_ReadsTheDumpIntoTheTargetDatabase_WithoutThePassword()
    {
        var arguments = RestoreCommands.RestoreArguments(Request(Message()), Credentials);

        arguments.TakeLast(2).Should().Equal("--binary-mode", "--database=shop_restore_20261211");
        arguments.Should().NotContain(a => a.Contains(Credentials.Password!, StringComparison.Ordinal));
    }

    [Fact]
    public void PgRestore_IntoANewDatabase_RunsInOneTransaction_WithoutCleaning()
    {
        var arguments = RestoreCommands.RestoreArguments(Request(Message(DbEngine.Postgresql)), Credentials);

        arguments.Should().Contain(["--dbname=shop_restore_20261211", "--single-transaction", "--exit-on-error"]);
        arguments.Should().NotContain("--clean").And.NotContain("--no-owner");
    }

    [Fact]
    public void PgRestore_Overwriting_Cleans_AndOnAnotherInstance_DropsOwners()
    {
        var same = RestoreCommands.RestoreArguments(Request(Message(DbEngine.Postgresql, target: "shop", overwrite: true)), Credentials);
        var other = RestoreCommands.RestoreArguments(Request(Message(DbEngine.Postgresql, OtherId, "shop", overwrite: true)), Credentials);

        same.Should().Contain(["--clean", "--if-exists"]).And.NotContain("--no-owner");
        other.Should().Contain(["--clean", "--if-exists", "--no-owner", "--no-privileges"]);
    }

    [Fact]
    public void Create_QuotesTheCheckedName_ForTheEngine()
    {
        var maria = RestoreCommands.CreateArguments(Request(Message()).Target, Credentials, "shop_restore");
        var postgres = RestoreCommands.CreateArguments(Request(Message(DbEngine.Postgresql)).Target, Credentials, "shop_restore");

        maria[^1].Should().Be("--execute=CREATE DATABASE `shop_restore`");
        postgres[^1].Should().Be("--command=CREATE DATABASE \"shop_restore\"");
        postgres.Should().Contain("--set=ON_ERROR_STOP=1");
        FluentActions.Invoking(() => RestoreCommands.CreateArguments(Request(Message()).Target, Credentials, "x`y")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AContainerClient_ReadsItsInput_ThroughDockerExecInteractive()
    {
        var message = Message();
        message.Target.Mode = DbAccessMode.DockerContainer;
        message.Target.ContainerId = new string('c', 64);
        var request = Request(message);

        var command = DumpCommands.Command(
            request.Target, DatabaseTool.MariaDb, RestoreCommands.RestoreArguments(request, Credentials), Credentials.Password, "/usr/bin/docker", readsInput: true);

        command.Arguments.Take(4).Should().Equal("exec", "--interactive", "--env", "MYSQL_PWD");
        command.Arguments.Should().Contain("mariadb").And.NotContain(a => a.Contains(Credentials.Password!, StringComparison.Ordinal));
    }

    /// <summary>06d: mongorestore renames the archive's namespaces to the target, reads its password on its input.</summary>
    [Fact]
    public void MongoDb_RestoresTheArchive_UnderTheTargetName_WithThePasswordOnTheInputOnly()
    {
        var request = Request(Message(DbEngine.Mongodb));

        request.SourceFile.Should().Be($"mongodb/{SourceId:D}/shop.archive");
        RestoreCommands.RestoreTool(DbEngine.Mongodb).Should().Be(DatabaseTool.MongoRestore);
        RestoreCommands.CreatesDatabase(DbEngine.Mongodb).Should().BeFalse();
        var arguments = RestoreCommands.RestoreArguments(request, Credentials);
        arguments.Should().Equal(
            "--username=restorer", "--authenticationDatabase=admin", "--quiet", "--archive", "--stopOnError",
            "--nsInclude=shop.*", "--nsFrom=shop.*", "--nsTo=shop_restore_20261211.*");
        var command = DumpCommands.Command(request.Target, DatabaseTool.MongoRestore, arguments, Credentials.Password, "/usr/bin/mongorestore", readsInput: true);
        command.Input.Should().Be("pw-Secret-1\n");
        command.Arguments.Should().NotContain(a => a.Contains("pw-Secret-1", StringComparison.Ordinal));
    }

    [Fact]
    public void MongoDb_Overwrite_DropsTheArchivesCollections()
    {
        var request = Request(Message(DbEngine.Mongodb, target: "shop", overwrite: true));

        RestoreCommands.RestoreArguments(request, Credentials).Should().EndWith("--drop");
    }

    [Fact]
    public void MongoDb_RefusesATargetNameWithADollar()
    {
        DatabaseRestoreRequest.TryCreate(Message(DbEngine.Mongodb, target: "shop$x"), out var error).Should().BeNull();
        error.Should().Contain("target database");
    }

    [Theory]
    [InlineData(DbEngine.Redis)]
    [InlineData(DbEngine.Sqlite)]
    public void AnEngineRestoredByHand_IsRefused(DbEngine engine)
    {
        var message = Message(engine);
        message.Target.Username = string.Empty;
        message.Target.HasPassword = false;
        if (engine == DbEngine.Sqlite)
        {
            message.Target.FilePath = "/srv/app.db";
        }

        DatabaseRestoreRequest.TryCreate(message, out var error).Should().BeNull();
        error.Should().Contain("restored by hand");
    }
}
