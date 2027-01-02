using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AddChatMembershipModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The actor of this stint's MembershipEvent.Added - the counterpart of the existing
            // EndedByAccountId, so the wire event's ActorAccountContextId can be derived per recipient
            // without a second copy on SyncChatChanges.
            migrationBuilder.AddColumn<string>(
                name: "AddedByAccountId",
                table: "SyncMemberships",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SyncMemberships_AddedByAccountId",
                table: "SyncMemberships",
                column: "AddedByAccountId");

            migrationBuilder.AddForeignKey(
                name: "FK_SyncMemberships_AddedByAccountId_SyncAccounts_Id",
                table: "SyncMemberships",
                column: "AddedByAccountId",
                principalTable: "SyncAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddColumn<DateTime>(
                name: "LegacyHistoryFromUtc",
                table: "SyncMemberships",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SyncMemberships_ChatId_AccountId_Active",
                table: "SyncMemberships",
                columns: new[] { "ChatId", "AccountId" },
                unique: true,
                filter: "\"State\" = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SyncMemberships_ChatId_AccountId_Active",
                table: "SyncMemberships");

            migrationBuilder.DropColumn(
                name: "LegacyHistoryFromUtc",
                table: "SyncMemberships");

            migrationBuilder.DropForeignKey(
                name: "FK_SyncMemberships_AddedByAccountId_SyncAccounts_Id",
                table: "SyncMemberships");

            migrationBuilder.DropIndex(
                name: "IX_SyncMemberships_AddedByAccountId",
                table: "SyncMemberships");

            migrationBuilder.DropColumn(
                name: "AddedByAccountId",
                table: "SyncMemberships");
        }
    }
}
