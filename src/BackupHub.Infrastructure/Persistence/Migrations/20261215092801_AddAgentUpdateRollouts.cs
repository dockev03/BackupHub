using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentUpdateRollouts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AgentUpdateRollouts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PackageId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: true),
                    WaveSize = table.Column<int>(type: "integer", nullable: false),
                    PilotFirst = table.Column<bool>(type: "boolean", nullable: false),
                    HaltOnFailure = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentUpdateRollouts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentUpdateRollouts_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AgentUpdateRolloutTargets",
                columns: table => new
                {
                    RolloutId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Wave = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SkipReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    UpdateId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentUpdateRolloutTargets", x => new { x.RolloutId, x.AgentId });
                    table.ForeignKey(
                        name: "FK_AgentUpdateRolloutTargets_AgentUpdateRollouts_RolloutId",
                        column: x => x.RolloutId,
                        principalTable: "AgentUpdateRollouts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentUpdateRolloutTargets_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AgentUpdateRolloutTargets_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentUpdateRolloutTargets_AgentId",
                table: "AgentUpdateRolloutTargets",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentUpdateRolloutTargets_TenantId",
                table: "AgentUpdateRolloutTargets",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentUpdateRollouts_Status",
                table: "AgentUpdateRollouts",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_AgentUpdateRollouts_TenantId_RequestedAt",
                table: "AgentUpdateRollouts",
                columns: new[] { "TenantId", "RequestedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentUpdateRolloutTargets");

            migrationBuilder.DropTable(
                name: "AgentUpdateRollouts");
        }
    }
}
