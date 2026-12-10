using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <summary>Measures of the repositories (05b, F13): size, snapshots and quota of the destination's account.</summary>
    public partial class AddRepositoryStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RepositoryStats",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    CollectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StoredBytes = table.Column<long>(type: "bigint", nullable: false),
                    UncompressedBytes = table.Column<long>(type: "bigint", nullable: false),
                    SnapshotCount = table.Column<long>(type: "bigint", nullable: false),
                    QuotaTotalBytes = table.Column<long>(type: "bigint", nullable: true),
                    QuotaUsedBytes = table.Column<long>(type: "bigint", nullable: true),
                    QuotaFreeBytes = table.Column<long>(type: "bigint", nullable: true),
                    QuotaTrashedBytes = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepositoryStats", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RepositoryStats_Repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "Repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RepositoryStats_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RepositoryStats_RepositoryId_CollectedAt",
                table: "RepositoryStats",
                columns: new[] { "RepositoryId", "CollectedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RepositoryStats_TenantId_CollectedAt",
                table: "RepositoryStats",
                columns: new[] { "TenantId", "CollectedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RepositoryStats");
        }
    }
}
