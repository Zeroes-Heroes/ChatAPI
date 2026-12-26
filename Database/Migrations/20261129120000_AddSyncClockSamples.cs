using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AddSyncClockSamples : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Part 3 of stage 17 (plan/continuation-03-clock.md). ONE additive table; no existing column
            // changes or backfill. Apply before serving the new probe method: part 3 already writes
            // evidence even though Seen acceptance waits for part 4. Stop/roll back probe writers
            // before dropping this table; dropping evidence makes referencing observations fall back.
            //
            // The original client observation column on SyncMessageRecipientStates is deliberately NOT
            // added here: it belongs to the write that accepts a Seen, which part 3 does not perform.
            migrationBuilder.CreateTable(
                name: "SyncClockSamples",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AccountId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    DeviceRegistrationId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    LocalInstanceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ConnectionId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ClientSentAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ServerReceivedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ServerSentAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    // The server-issued sample id is the key: one row per answered probe, and a device can
                    // only ever cite a row this server wrote.
                    table.PrimaryKey("PK_SyncClockSamples", x => x.Id);
                    // One server clock, in this order. The issuing service refuses to write a reversed pair
                    // rather than minting evidence whose own uncertainty interval is inverted.
                    table.CheckConstraint("CK_SyncClockSamples_ServerOrder", "\"ServerSentAtUtc\" >= \"ServerReceivedAtUtc\"");
                    // Composite: the registration must belong to the same account as the sample.
                    table.ForeignKey(
                        name: "FK_SyncClockSamples_Account_Device",
                        columns: x => new { x.AccountId, x.DeviceRegistrationId },
                        principalTable: "SyncDeviceRegistrations",
                        principalColumns: new[] { "AccountId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    // Composite: the SQLite copy must belong to that same registration.
                    table.ForeignKey(
                        name: "FK_SyncClockSamples_Device_Instance",
                        columns: x => new { x.DeviceRegistrationId, x.LocalInstanceId },
                        principalTable: "SyncLocalInstances",
                        principalColumns: new[] { "DeviceRegistrationId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            // Both composite foreign keys need their own index: the primary key is the sample id alone and
            // mentions none of these columns.
            migrationBuilder.CreateIndex(
                name: "IX_SyncClockSamples_AccountId_DeviceRegistrationId",
                table: "SyncClockSamples",
                columns: new[] { "AccountId", "DeviceRegistrationId" });

            migrationBuilder.CreateIndex(
                name: "IX_SyncClockSamples_DeviceRegistrationId_LocalInstanceId",
                table: "SyncClockSamples",
                columns: new[] { "DeviceRegistrationId", "LocalInstanceId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Evidence only: dropping the table cannot corrupt an accepted Seen, because part 3 accepts
            // none. Rolling back after part 4 would, which is that part's own ordering concern.
            migrationBuilder.DropTable(
                name: "SyncClockSamples");
        }
    }
}
