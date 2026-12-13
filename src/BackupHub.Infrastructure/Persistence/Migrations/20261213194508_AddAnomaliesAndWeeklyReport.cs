using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAnomaliesAndWeeklyReport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "JobAnomalies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Metric = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Value = table.Column<long>(type: "bigint", nullable: false),
                    Usual = table.Column<long>(type: "bigint", nullable: false),
                    Ratio = table.Column<double>(type: "double precision", nullable: true),
                    DetectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobAnomalies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_JobAnomalies_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_JobAnomalies_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NotificationSettings",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReportDay = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReportHour = table.Column<int>(type: "integer", nullable: false),
                    ReportTimeZone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AnomalyFactor = table.Column<int>(type: "integer", nullable: false),
                    LastReportAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationSettings", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_NotificationSettings_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_JobAnomalies_AgentId",
                table: "JobAnomalies",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_JobAnomalies_JobId_DetectedAt",
                table: "JobAnomalies",
                columns: new[] { "JobId", "DetectedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_JobAnomalies_RunId_Metric",
                table: "JobAnomalies",
                columns: new[] { "RunId", "Metric" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobAnomalies_TenantId_DetectedAt",
                table: "JobAnomalies",
                columns: new[] { "TenantId", "DetectedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JobAnomalies");

            migrationBuilder.DropTable(
                name: "NotificationSettings");
        }
    }
}
