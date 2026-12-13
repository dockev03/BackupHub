using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NotificationChannels",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    Settings = table.Column<string>(type: "jsonb", nullable: false),
                    ProtectedSecrets = table.Column<string>(type: "text", nullable: true),
                    UrlHost = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    HasToken = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationChannels", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NotificationChannels_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NotificationRules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Event = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ChannelId = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Filter = table.Column<string>(type: "jsonb", nullable: false),
                    Recipients = table.Column<string[]>(type: "text[]", nullable: false),
                    Threshold = table.Column<int>(type: "integer", nullable: true),
                    CooldownMinutes = table.Column<int>(type: "integer", nullable: false),
                    GroupSeconds = table.Column<int>(type: "integer", nullable: false),
                    NotifyRecovery = table.Column<bool>(type: "boolean", nullable: false),
                    OwnerJobId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NotificationRules_BackupJobs_OwnerJobId",
                        column: x => x.OwnerJobId,
                        principalTable: "BackupJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NotificationRules_NotificationChannels_ChannelId",
                        column: x => x.ChannelId,
                        principalTable: "NotificationChannels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NotificationRules_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NotificationConditions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: false),
                    Event = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SubjectKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationConditions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NotificationConditions_NotificationRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "NotificationRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NotificationConditions_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NotificationDeliveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChannelId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChannelType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ChannelName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: true),
                    Event = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Items = table.Column<string>(type: "jsonb", nullable: false),
                    Recipients = table.Column<string[]>(type: "text[]", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    GroupUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationDeliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NotificationDeliveries_NotificationChannels_ChannelId",
                        column: x => x.ChannelId,
                        principalTable: "NotificationChannels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_NotificationDeliveries_NotificationRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "NotificationRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_NotificationDeliveries_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NotificationEmissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: false),
                    Event = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SubjectKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EventKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationEmissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NotificationEmissions_NotificationRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "NotificationRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NotificationEmissions_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationChannels_TenantId",
                table: "NotificationChannels",
                column: "TenantId",
                unique: true,
                filter: "\"IsDefault\"");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationConditions_RuleId_Event_SubjectKey",
                table: "NotificationConditions",
                columns: new[] { "RuleId", "Event", "SubjectKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NotificationConditions_TenantId_SubjectKey",
                table: "NotificationConditions",
                columns: new[] { "TenantId", "SubjectKey" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationDeliveries_ChannelId",
                table: "NotificationDeliveries",
                column: "ChannelId");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationDeliveries_RuleId_Status",
                table: "NotificationDeliveries",
                columns: new[] { "RuleId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationDeliveries_Status_NextAttemptAt",
                table: "NotificationDeliveries",
                columns: new[] { "Status", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationDeliveries_TenantId_CreatedAt",
                table: "NotificationDeliveries",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationEmissions_RuleId_EventKey",
                table: "NotificationEmissions",
                columns: new[] { "RuleId", "EventKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NotificationEmissions_RuleId_Event_SubjectKey_CreatedAt",
                table: "NotificationEmissions",
                columns: new[] { "RuleId", "Event", "SubjectKey", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationEmissions_TenantId_CreatedAt",
                table: "NotificationEmissions",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationRules_ChannelId",
                table: "NotificationRules",
                column: "ChannelId");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationRules_OwnerJobId_Event",
                table: "NotificationRules",
                columns: new[] { "OwnerJobId", "Event" },
                unique: true,
                filter: "\"OwnerJobId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationRules_TenantId_Event",
                table: "NotificationRules",
                columns: new[] { "TenantId", "Event" });

            // Phase 08: the e-mail alerts of each job (F36) become rules owned by the job on the tenant's default e-mail
            // channel, a lateness already reported stays open (its recovery will be told), and the 05c mail queue
            // becomes the send log. Then the old table and columns go.
            migrationBuilder.Sql("""
                INSERT INTO "NotificationChannels" ("Id", "TenantId", "Type", "Name", "Enabled", "IsDefault", "Settings", "ProtectedSecrets", "UrlHost", "HasToken", "CreatedAt", "UpdatedAt")
                SELECT gen_random_uuid(), t."TenantId", 'Email', 'E-mail', TRUE, TRUE, '{"recipients":[],"chatId":null}'::jsonb, NULL, NULL, FALSE, now(), now()
                FROM (SELECT "TenantId" FROM "BackupJobs" UNION SELECT "TenantId" FROM "MailMessages") AS t;

                INSERT INTO "NotificationRules" ("Id", "TenantId", "Name", "Event", "ChannelId", "Enabled", "Filter", "Recipients", "Threshold", "CooldownMinutes", "GroupSeconds", "NotifyRecovery", "OwnerJobId", "CreatedAt", "UpdatedAt")
                SELECT gen_random_uuid(), j."TenantId", '', e."Event", c."Id",
                       CASE e."Event" WHEN 'RunFailed' THEN j."AlertOnFailure" WHEN 'RunSucceeded' THEN j."AlertOnSuccess" ELSE j."AlertOnLate" END,
                       jsonb_build_object('agentIds', '[]'::jsonb, 'groupIds', '[]'::jsonb, 'jobIds', jsonb_build_array(j."Id")),
                       j."AlertRecipients", NULL, 0, 0, e."Event" <> 'RunSucceeded', j."Id", now(), now()
                FROM "BackupJobs" AS j
                JOIN "NotificationChannels" AS c ON c."TenantId" = j."TenantId" AND c."IsDefault"
                CROSS JOIN (VALUES ('RunFailed'), ('RunSucceeded'), ('JobLate')) AS e("Event");

                INSERT INTO "NotificationConditions" ("Id", "TenantId", "RuleId", "Event", "SubjectKey", "OpenedAt")
                SELECT gen_random_uuid(), r."TenantId", r."Id", 'JobLate', 'job:' || replace(j."Id"::text, '-', ''), j."LateNotifiedAt"
                FROM "BackupJobs" AS j
                JOIN "NotificationRules" AS r ON r."OwnerJobId" = j."Id" AND r."Event" = 'JobLate' AND r."Enabled"
                WHERE j."LateNotifiedAt" IS NOT NULL;

                INSERT INTO "NotificationDeliveries" ("Id", "TenantId", "ChannelId", "ChannelType", "ChannelName", "RuleId", "Event", "Items", "Recipients", "Status", "Attempts", "NextAttemptAt", "GroupUntil", "LastError", "CreatedAt", "SentAt")
                SELECT m."Id", m."TenantId", c."Id", 'Email', c."Name", NULL,
                       CASE m."Kind" WHEN 'JobRecovered' THEN 'Recovered' ELSE m."Kind" END,
                       jsonb_build_array(m."Model" || CASE WHEN m."Kind" = 'JobRecovered' THEN '{"recoveredFrom":"JobLate"}'::jsonb ELSE '{}'::jsonb END),
                       m."Recipients", m."Status", m."Attempts", m."NextAttemptAt", NULL, m."LastError", m."CreatedAt", m."SentAt"
                FROM "MailMessages" AS m
                JOIN "NotificationChannels" AS c ON c."TenantId" = m."TenantId" AND c."IsDefault"
                WHERE m."Kind" <> 'Test';
                """);

            migrationBuilder.DropTable(
                name: "MailMessages");

            migrationBuilder.DropColumn(
                name: "AlertOnFailure",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "AlertOnLate",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "AlertOnSuccess",
                table: "BackupJobs");

            migrationBuilder.DropColumn(
                name: "AlertRecipients",
                table: "BackupJobs");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NotificationConditions");

            migrationBuilder.DropTable(
                name: "NotificationDeliveries");

            migrationBuilder.DropTable(
                name: "NotificationEmissions");

            migrationBuilder.DropTable(
                name: "NotificationRules");

            migrationBuilder.DropTable(
                name: "NotificationChannels");

            migrationBuilder.AddColumn<bool>(
                name: "AlertOnFailure",
                table: "BackupJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AlertOnLate",
                table: "BackupJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AlertOnSuccess",
                table: "BackupJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string[]>(
                name: "AlertRecipients",
                table: "BackupJobs",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.CreateTable(
                name: "MailMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DedupKey = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Model = table.Column<string>(type: "jsonb", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Recipients = table.Column<string[]>(type: "text[]", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailMessages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MailMessages_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MailMessages_Status_NextAttemptAt",
                table: "MailMessages",
                columns: new[] { "Status", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MailMessages_TenantId_CreatedAt",
                table: "MailMessages",
                columns: new[] { "TenantId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MailMessages_TenantId_DedupKey",
                table: "MailMessages",
                columns: new[] { "TenantId", "DedupKey" },
                unique: true);
        }
    }
}
