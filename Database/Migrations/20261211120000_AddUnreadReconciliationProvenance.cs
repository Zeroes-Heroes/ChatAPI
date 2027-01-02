using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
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
