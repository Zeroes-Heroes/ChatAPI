using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AddObservedSeen : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "SeenAcceptedSequence",
                table: "SyncMessageRecipientStates",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SeenClientReportedAtUtc",
                table: "SyncMessageRecipientStates",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ObservedSeenClientReportedAtUtc",
                table: "SyncMessageDeviceStates",
                type: "timestamp with time zone",
                nullable: true);

            // Zero means "accepted before acceptance order was recorded", which is exactly what these rows
            // are: they sort ahead of everything accepted afterwards and keep their previous deterministic
            // instant/reason tie-break among themselves. One statement, in the same migration as the CHECK,
            // so no window exists in which a Seen row has no marker. It rewrites only rows that already
            // carry a Seen, under the traffic pause the rollout above requires.
            migrationBuilder.Sql(
                "UPDATE \"SyncMessageRecipientStates\" SET \"SeenAcceptedSequence\" = 0 WHERE \"SeenAtUtc\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SyncMessageRecipientStates_SeenOrder",
                table: "SyncMessageRecipientStates",
                sql: "\"SeenAtUtc\" IS NULL OR (\"SeenAcceptedSequence\" IS NOT NULL AND \"SeenAcceptedSequence\" >= 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SyncMessageRecipientStates_SeenOrder",
                table: "SyncMessageRecipientStates");

            migrationBuilder.DropColumn(
                name: "SeenAcceptedSequence",
                table: "SyncMessageRecipientStates");

            migrationBuilder.DropColumn(
                name: "SeenClientReportedAtUtc",
                table: "SyncMessageRecipientStates");

            migrationBuilder.DropColumn(
                name: "ObservedSeenClientReportedAtUtc",
                table: "SyncMessageDeviceStates");
        }
    }
}
