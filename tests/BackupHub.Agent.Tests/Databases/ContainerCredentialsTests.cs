using System.Text.Json;
using BackupHub.Agent.Databases;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06a-3: « credentials from the container ». A fixed template reads a closed list of variables; a user and
/// password set comes before the administrator's; <c>_FILE</c> variants are not read.
/// </summary>
public sealed class ContainerCredentialsTests
{
    private static string[] Lines(params string[] entries) => [.. entries.Select(e => JsonSerializer.Serialize(e))];

    private static Dictionary<string, string> Values(DbEngine engine, params string[] entries) =>
        ContainerCredentials.ParseVariables(engine, Lines(entries));

    [Fact]
    public void TheTemplate_NamesOnlyTheEnginesVariables()
    {
        var format = ContainerCredentials.InspectFormat(DbEngine.Postgresql);

        format.Should().Be("{{range .Config.Env}}{{if eq (index (split . \"=\") 0) \"POSTGRES_USER\" \"POSTGRES_PASSWORD\" \"POSTGRESQL_USERNAME\" \"POSTGRESQL_PASSWORD\" \"POSTGRESQL_POSTGRES_PASSWORD\"}}{{json .}}{{println}}{{end}}{{end}}");
        ContainerCredentials.VariableNames(DbEngine.Mariadb).Should().NotContain(n => n.EndsWith("_FILE", StringComparison.Ordinal));
    }

    [Fact]
    public void Parsing_KeepsExpectedNamesOnly_AndSplitsAtTheFirstEquals()
    {
        var values = ContainerCredentials.ParseVariables(DbEngine.Mysql, [.. Lines("MYSQL_ROOT_PASSWORD=a=b", "PATH=/usr/bin", "MYSQL_PASSWORD_FILE=/run/secrets/x"), "not json", "\"NOEQUALS\""]);

        values.Should().Equal(new Dictionary<string, string> { ["MYSQL_ROOT_PASSWORD"] = "a=b" });
    }

    [Fact]
    public void AUserSet_ComesBeforeTheAdministrator()
    {
        var values = Values(DbEngine.Mariadb, "MARIADB_ROOT_PASSWORD=root-secret", "MARIADB_USER=app", "MARIADB_PASSWORD=app-secret");

        ContainerCredentials.Choose(DbEngine.Mariadb, values, null, out _).Should().Be(new DatabaseCredentials("app", "app-secret"));
    }

    [Fact]
    public void TheInstancesUser_PicksItsSet()
    {
        var values = Values(DbEngine.Mariadb, "MARIADB_ROOT_PASSWORD=root-secret", "MARIADB_USER=app", "MARIADB_PASSWORD=app-secret");

        ContainerCredentials.Choose(DbEngine.Mariadb, values, "root", out _).Should().Be(new DatabaseCredentials("root", "root-secret"));
        ContainerCredentials.Choose(DbEngine.Mariadb, values, "other", out var error).Should().BeNull();
        error.Should().Contain("other").And.NotContain("secret");
    }

    [Fact]
    public void PostgresUser_DefaultsToPostgres()
    {
        ContainerCredentials.Choose(DbEngine.Postgresql, Values(DbEngine.Postgresql, "POSTGRES_PASSWORD=pg"), null, out _)
            .Should().Be(new DatabaseCredentials("postgres", "pg"));
    }

    [Fact]
    public void OnlyFileVariants_AreRefused_WithAClearMessage()
    {
        var values = Values(DbEngine.Postgresql, "POSTGRES_PASSWORD_FILE=/run/secrets/pg");

        ContainerCredentials.Choose(DbEngine.Postgresql, values, null, out var error).Should().BeNull();
        error.Should().Contain("_FILE").And.Contain("store");
    }

    [Fact]
    public void AnUnsafeUserInTheContainer_IsRefused_WithoutItsValue()
    {
        var values = Values(DbEngine.Mysql, "MYSQL_USER=--host=evil", "MYSQL_PASSWORD=x");

        ContainerCredentials.Choose(DbEngine.Mysql, values, null, out var error).Should().BeNull();
        error.Should().Contain("MYSQL_USER").And.NotContain("evil");
    }

    [Fact]
    public void Credentials_NeverPrintTheirPassword()
    {
        new DatabaseCredentials("app", "top-secret").ToString().Should().NotContain("top-secret");
    }
}
