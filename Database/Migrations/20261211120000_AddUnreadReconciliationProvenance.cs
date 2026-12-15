using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <summary>
    /// Part 4d of stage 17 (plan/continuation-04d-visible-seen-unread.md): the two facts a device needs
    /// in order to decide, EXACTLY, whether an unread count it is holding still counts a message it has
    /// read locally. Additive nullable columns, no backfill, no CHECK, no type or nullability change
    /// to anything that exists, and no change to any value already stored.
    ///
    /// <c>SyncMessageRecipientStates.SeenScopeSequence</c> is the position allocated by the transaction
    /// that wrote THAT ROW's Seen. It is NOT a second copy of <c>SeenAcceptedSequence</c>: that column is
    /// the person's CANONICAL first mark and is deliberately copied forward onto later stints' rows, so
    /// for a copied mark it names a transaction that never touched the stint whose counter is in
    /// question - and always sits below the real transition. The canonical column, its ordering and the
    /// public Seen it produces are untouched here.
    ///
    /// <c>SyncUnreadStates.AccountedThroughChangeSequence</c> is the change position a stored count
    /// accounts for, written by every writer of the row from inside its own transaction while it holds
    /// the chat's counter row.
    ///
    /// AccountedThroughUnreadVersion binds that marker to the exact counter version. An old writer
    /// can retain a previously non-null marker while changing the counter: the new projection then
    /// rejects the mismatched version instead of claiming stale provenance. SeenScopeNeverCounted
    /// records the actual HistoryShared transition separately from the copied canonical SeenReason.
    /// Apply the schema before new replicas. Historical/null or version-mismatched provenance remains
    /// explicitly unknown; no historical transition is invented by a backfill.
    /// </summary>
    public partial class AddUnreadReconciliationProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "SeenScopeSequence",
                table: "SyncMessageRecipientStates",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AccountedThroughChangeSequence",
                table: "SyncUnreadStates",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AccountedThroughUnreadVersion",
                table: "SyncUnreadStates",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SeenScopeNeverCounted",
                table: "SyncMessageRecipientStates",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back loses provenance, never state: no public mark, no count and no ordering is
            // derived from either column, so a rolled-back server behaves exactly like an older peer and
            // its clients fall back to publishing no local unread overlay.
            migrationBuilder.DropColumn(
                name: "SeenScopeSequence",
                table: "SyncMessageRecipientStates");

            migrationBuilder.DropColumn(
                name: "AccountedThroughChangeSequence",
                table: "SyncUnreadStates");

            migrationBuilder.DropColumn(
                name: "AccountedThroughUnreadVersion",
                table: "SyncUnreadStates");

            migrationBuilder.DropColumn(
                name: "SeenScopeNeverCounted",
                table: "SyncMessageRecipientStates");
        }
    }
}
