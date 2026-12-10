using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <summary>Hooks of the jobs (05b): names of hooks declared in the agent's agent.json; existing jobs have none.</summary>
    public partial class AddJobHooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ContinueOnPreHookFailure",
                table: "BackupJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PostHook",
                table: "BackupJobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreHook",
                table: "BackupJobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ContinueOnPreHookFailure",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "PostHook",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "PreHook",
                table: "BackupJobs");
        }
    }
}
