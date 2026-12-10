using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <summary>Schedule and retention of the jobs (05a-1): existing jobs stay on demand, keep everything, catch up and prune weekly.</summary>
    public partial class AddJobSchedule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CatchUp",
                table: "BackupJobs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Cron",
                table: "BackupJobs",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "KeepDaily",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "KeepLast",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "KeepMonthly",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "KeepWeekly",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "KeepYearly",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PruneMode",
                table: "BackupJobs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Weekly");

            migrationBuilder.AddColumn<string>(
                name: "TimeZone",
                table: "BackupJobs",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "Europe/Paris");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CatchUp",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "Cron",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "KeepDaily",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "KeepLast",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "KeepMonthly",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "KeepWeekly",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "KeepYearly",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "PruneMode",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "TimeZone",
                table: "BackupJobs");
        }
    }
}
