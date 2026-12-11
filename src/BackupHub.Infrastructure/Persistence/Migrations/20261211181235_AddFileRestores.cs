using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFileRestores : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FileRestores",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    SnapshotId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Paths = table.Column<List<string>>(type: "text[]", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SecretsIssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RestoreDirectory = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    EntriesRestored = table.Column<long>(type: "bigint", nullable: true),
                    BytesRestored = table.Column<long>(type: "bigint", nullable: true),
                    DurationMs = table.Column<long>(type: "bigint", nullable: true),
                    Message = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FileRestores", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FileRestores_Agents_SourceAgentId",
                        column: x => x.SourceAgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FileRestores_Agents_TargetAgentId",
                        column: x => x.TargetAgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FileRestores_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FileRestores_JobId_RequestedAt",
                table: "FileRestores",
                columns: new[] { "JobId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_FileRestores_SourceAgentId_RequestedAt",
                table: "FileRestores",
                columns: new[] { "SourceAgentId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_FileRestores_Status_LastSeenAt",
                table: "FileRestores",
                columns: new[] { "Status", "LastSeenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_FileRestores_TargetAgentId_RequestedAt",
                table: "FileRestores",
                columns: new[] { "TargetAgentId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_FileRestores_TenantId_RequestedAt",
                table: "FileRestores",
                columns: new[] { "TenantId", "RequestedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FileRestores");
        }
    }
}
