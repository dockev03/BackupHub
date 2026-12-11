using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The sources of a job become typed (PHASE-06): each path of the former <c>text[]</c> column becomes
    /// <c>{"type":"path","path":...}</c> in a <c>jsonb</c> array, in the same order. PostgreSQL refuses a subquery in
    /// <c>ALTER COLUMN ... USING</c>, hence a new column filled then renamed.
    /// </summary>
    public partial class TypedJobSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TypedSources",
                table: "BackupJobs",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.Sql("""
                UPDATE "BackupJobs" SET "TypedSources" = COALESCE(
                    (SELECT jsonb_agg(jsonb_build_object('type', 'path', 'path', s.path) ORDER BY s.position)
                     FROM unnest("Sources") WITH ORDINALITY AS s(path, position)),
                    '[]'::jsonb);
                """);

            migrationBuilder.DropColumn(name: "Sources", table: "BackupJobs");
            migrationBuilder.RenameColumn(name: "TypedSources", table: "BackupJobs", newName: "Sources");
            migrationBuilder.Sql("""ALTER TABLE "BackupJobs" ALTER COLUMN "Sources" DROP DEFAULT;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "PathSources",
                table: "BackupJobs",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            // Only path sources existed before: any other kind is dropped.
            migrationBuilder.Sql("""
                UPDATE "BackupJobs" SET "PathSources" = COALESCE(
                    (SELECT array_agg(e.value->>'path' ORDER BY e.position)
                     FROM jsonb_array_elements("Sources") WITH ORDINALITY AS e(value, position)
                     WHERE e.value->>'type' = 'path'),
                    '{}');
                """);

            migrationBuilder.DropColumn(name: "Sources", table: "BackupJobs");
            migrationBuilder.RenameColumn(name: "PathSources", table: "BackupJobs", newName: "Sources");
            migrationBuilder.Sql("""ALTER TABLE "BackupJobs" ALTER COLUMN "Sources" DROP DEFAULT;""");
        }
    }
}
