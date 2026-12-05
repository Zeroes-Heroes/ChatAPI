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
            // Part 4a of stage 17 (plan/continuation-04a-seen-server.md): the columns the SERVER half of
            // Seen needs. Three additive nullable columns, one backfill and one CHECK - no type or
            // nullability change to anything that exists.
            //
            // This needs a COORDINATED rollout (docs/server-data-migrations.md): pause mutating traffic,
            // apply this, upgrade EVERY replica that writes statuses - MessageAcceptanceService (OwnSend)
            // and ChatMembershipService (HistoryShared) write Seen rows, not only sync-receipt - then
            // resume. An un-upgraded writer does not know about the acceptance marker, and its Seen row
            // would otherwise sort as the historical zero, outranking every mark accepted since and
            // becoming the public answer. The CHECK below makes such a write FAIL instead: a refused write
            // is loud and recoverable, a silently mis-ordered public Seen is neither.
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
            // Rolling back loses MEANING, not just storage, so stop the new writers first and accept both
            // losses explicitly. Without SeenAcceptedSequence the surviving rows are orderable only by
            // their instants - the precise rule part 4a exists to replace - so a public mark accepted
            // after a later-delivered EARLIER observation moves backwards on the first read afterwards.
            // Without the two original-instant columns, a selected time that fell back to the server's
            // receipt time can no longer be explained at all.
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
