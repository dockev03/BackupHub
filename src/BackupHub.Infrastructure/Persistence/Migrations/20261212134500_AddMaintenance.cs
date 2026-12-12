using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 07b: the existing repositories and jobs get the defaults of the domain (checked and tested weekly).
            migrationBuilder.AddColumn<bool>(
                name: "IntegrityEnabled",
                table: "Repositories",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "IntegrityFullMonthly",
                table: "Repositories",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "IntegrityIntervalDays",
                table: "Repositories",
                type: "integer",
                nullable: false,
                defaultValue: 7);

            migrationBuilder.AddColumn<int>(
                name: "IntegritySubsetPercent",
                table: "Repositories",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddColumn<bool>(
                name: "RestoreTestEnabled",
                table: "BackupJobs",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "RestoreTestIntervalDays",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 7);

            migrationBuilder.AddColumn<int>(
                name: "RestoreTestSampleSize",
                table: "BackupJobs",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.CreateTable(
                name: "DeletionRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SnapshotIds = table.Column<List<string>>(type: "text[]", nullable: false),
                    EffectiveAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    MinimumAgeDays = table.Column<int>(type: "integer", nullable: false),
                    CancelledBy = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: true),
                    Message = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletionRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeletionRequests_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DeletionRequests_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "IntegrityChecks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReadDataPercent = table.Column<int>(type: "integer", nullable: false),
                    Damaged = table.Column<bool>(type: "boolean", nullable: true),
                    ErrorCount = table.Column<int>(type: "integer", nullable: true),
                    BrokenPacks = table.Column<List<string>>(type: "text[]", nullable: false),
                    Errors = table.Column<List<string>>(type: "text[]", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: true),
                    Message = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntegrityChecks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IntegrityChecks_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_IntegrityChecks_Repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "Repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_IntegrityChecks_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProtectionSettings",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    MinimumRetentionDays = table.Column<int>(type: "integer", nullable: true),
                    DeletionGraceHours = table.Column<int>(type: "integer", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProtectionSettings", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_ProtectionSettings_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RestoreTests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SampleSize = table.Column<int>(type: "integer", nullable: false),
                    Passed = table.Column<bool>(type: "boolean", nullable: true),
                    SnapshotId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CandidateFiles = table.Column<long>(type: "bigint", nullable: true),
                    Files = table.Column<string>(type: "jsonb", nullable: false),
                    TemporaryFilesLeft = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: true),
                    Message = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestoreTests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RestoreTests_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RestoreTests_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeletionRequests_AgentId",
                table: "DeletionRequests",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_DeletionRequests_JobId_RequestedAt",
                table: "DeletionRequests",
                columns: new[] { "JobId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DeletionRequests_Status_EffectiveAt",
                table: "DeletionRequests",
                columns: new[] { "Status", "EffectiveAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DeletionRequests_Status_LastSeenAt",
                table: "DeletionRequests",
                columns: new[] { "Status", "LastSeenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DeletionRequests_TenantId",
                table: "DeletionRequests",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_IntegrityChecks_AgentId",
                table: "IntegrityChecks",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_IntegrityChecks_RepositoryId_RequestedAt",
                table: "IntegrityChecks",
                columns: new[] { "RepositoryId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_IntegrityChecks_Status_LastSeenAt",
                table: "IntegrityChecks",
                columns: new[] { "Status", "LastSeenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_IntegrityChecks_TenantId",
                table: "IntegrityChecks",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_RestoreTests_AgentId",
                table: "RestoreTests",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_RestoreTests_JobId_RequestedAt",
                table: "RestoreTests",
                columns: new[] { "JobId", "RequestedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RestoreTests_Status_LastSeenAt",
                table: "RestoreTests",
                columns: new[] { "Status", "LastSeenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RestoreTests_TenantId",
                table: "RestoreTests",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeletionRequests");

            migrationBuilder.DropTable(
                name: "IntegrityChecks");

            migrationBuilder.DropTable(
                name: "ProtectionSettings");

            migrationBuilder.DropTable(
                name: "RestoreTests");

            migrationBuilder.DropColumn(
                name: "IntegrityEnabled",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "IntegrityFullMonthly",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "IntegrityIntervalDays",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "IntegritySubsetPercent",
                table: "Repositories");

            migrationBuilder.DropColumn(
                name: "RestoreTestEnabled",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "RestoreTestIntervalDays",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "RestoreTestSampleSize",
                table: "BackupJobs");
        }
    }
}
