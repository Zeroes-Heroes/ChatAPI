using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AddPrivatePush : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SyncPushRegistrations",
                columns: table => new
                {
                    DeviceRegistrationId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Platform = table.Column<int>(type: "integer", nullable: false),
                    Token = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    NotificationsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncPushRegistrations", x => x.DeviceRegistrationId);
                    table.CheckConstraint("CK_SyncPushRegistrations_EndedNotBeforeCreated", "\"EndedAtUtc\" IS NULL OR \"EndedAtUtc\" >= \"CreatedAtUtc\"");
                    table.ForeignKey(
                        name: "FK_SyncPushRegistrations_DeviceRegistrationId_SyncDeviceRegistrations",
                        column: x => x.DeviceRegistrationId,
                        principalTable: "SyncDeviceRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SyncPushTasks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SubjectUserId = table.Column<int>(type: "integer", nullable: false),
                    LegacyChatId = table.Column<int>(type: "integer", nullable: true),
                    SyncMessageId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    LegacyMessageId = table.Column<int>(type: "integer", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DueAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    FailureCount = table.Column<int>(type: "integer", nullable: false),
                    LeaseOwner = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    LeasedUntilUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncPushTasks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SyncPushTaskRecipients",
                columns: table => new
                {
                    TaskId = table.Column<long>(type: "bigint", nullable: false),
                    RecipientUserId = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    DecidedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncPushTaskRecipients", x => new { x.TaskId, x.RecipientUserId });
                    table.CheckConstraint("CK_SyncPushTaskRecipients_OutcomeRequiresDecision", "(\"Outcome\" IS NULL) = (\"DecidedAtUtc\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_SyncPushTaskRecipients_TaskId_SyncPushTasks",
                        column: x => x.TaskId,
                        principalTable: "SyncPushTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SyncPushRegistrations_Token_Active",
                table: "SyncPushRegistrations",
                column: "Token",
                unique: true,
                filter: "\"EndedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SyncPushTasks_LegacyMessageId",
                table: "SyncPushTasks",
                column: "LegacyMessageId",
                unique: true,
                filter: "\"LegacyMessageId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SyncPushTasks_Status_DueAtUtc_Id",
                table: "SyncPushTasks",
                columns: new[] { "Status", "DueAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SyncPushTasks_SyncMessageId",
                table: "SyncPushTasks",
                column: "SyncMessageId",
                unique: true,
                filter: "\"SyncMessageId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SyncPushRegistrations");

            migrationBuilder.DropTable(
                name: "SyncPushTaskRecipients");

            migrationBuilder.DropTable(
                name: "SyncPushTasks");
        }
    }
}
