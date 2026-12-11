using BackupHub.Agent.Docker;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Docker;

/// <summary>Phase 06, sub-step 06a-2 (F02): engines recognized by the image, credentials by variable names only.</summary>
public sealed class DockerEnginesTests
{
    [Theory]
    [InlineData("postgres:17", DbEngine.Postgresql, "17")]
    [InlineData("mirror.gcr.io/library/postgres:18-alpine", DbEngine.Postgresql, "18-alpine")]
    [InlineData("postgis/postgis:16-3.4", DbEngine.Postgresql, "16-3.4")]
    [InlineData("bitnami/postgresql:16.4.0", DbEngine.Postgresql, "16.4.0")]
    [InlineData("mariadb:11.4", DbEngine.Mariadb, "11.4")]
    [InlineData("docker.io/bitnami/mariadb", DbEngine.Mariadb, "")]
    [InlineData("mysql:latest", DbEngine.Mysql, "")]
    [InlineData("container-registry.oracle.com/mysql/mysql-server:8.0", DbEngine.Mysql, "8.0")]
    [InlineData("mongo:7@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", DbEngine.Mongodb, "7")]
    [InlineData("registry.local:5000/redis:7.4", DbEngine.Redis, "7.4")]
    [InlineData("Redis:7", DbEngine.Redis, "7")]
    [InlineData("nginx:1.27", DbEngine.Unspecified, "")]
    [InlineData("postgres-exporter:1", DbEngine.Unspecified, "")]
    [InlineData("myorg/postgres-backup:2", DbEngine.Unspecified, "")]
    public void Detect_ReadsTheEngineAndTheTag(string image, DbEngine engine, string version)
    {
        DockerEngines.Detect(image).Should().Be((engine, version));
    }

    [Theory]
    [InlineData(DbEngine.Postgresql, new string[0], 5432u)]
    [InlineData(DbEngine.Postgresql, new[] { "5432/tcp" }, 5432u)]
    [InlineData(DbEngine.Postgresql, new[] { "6543/tcp", "5433/tcp", "53/udp" }, 5433u)]
    [InlineData(DbEngine.Mariadb, new[] { "3306/tcp", "33060/tcp" }, 3306u)]
    [InlineData(DbEngine.Redis, new[] { "bad/tcp" }, 6379u)]
    public void Port_PrefersTheEnginePort(DbEngine engine, string[] exposed, uint expected)
    {
        DockerEngines.Port(engine, exposed).Should().Be(expected);
    }

    [Theory]
    [InlineData(DbEngine.Postgresql, "POSTGRES_PASSWORD", true)]
    [InlineData(DbEngine.Postgresql, "POSTGRES_PASSWORD_FILE", false)]
    [InlineData(DbEngine.Postgresql, "POSTGRES_USER", false)]
    [InlineData(DbEngine.Postgresql, "POSTGRESQL_USERNAME,POSTGRESQL_PASSWORD", true)]
    [InlineData(DbEngine.Mariadb, "MARIADB_ROOT_PASSWORD", true)]
    [InlineData(DbEngine.Mariadb, "MARIADB_USER", false)]
    [InlineData(DbEngine.Mariadb, "MARIADB_USER,MARIADB_PASSWORD_FILE", false)]
    [InlineData(DbEngine.Mysql, "MARIADB_ROOT_PASSWORD", false)]
    [InlineData(DbEngine.Mysql, "MYSQL_ROOT_PASSWORD", true)]
    [InlineData(DbEngine.Mongodb, "MONGO_INITDB_ROOT_PASSWORD", false)]
    [InlineData(DbEngine.Mongodb, "MONGO_INITDB_ROOT_USERNAME,MONGO_INITDB_ROOT_PASSWORD", true)]
    [InlineData(DbEngine.Redis, "PATH", false)]
    [InlineData(DbEngine.Redis, "REDIS_PASSWORD", true)]
    [InlineData(DbEngine.Unspecified, "POSTGRES_PASSWORD", false)]
    public void HasCredentials_NeedsAWholeSet_WithoutFileVariants(DbEngine engine, string names, bool expected)
    {
        DockerEngines.HasCredentials(engine, names.Split(',').ToHashSet(StringComparer.Ordinal)).Should().Be(expected);
    }
}
