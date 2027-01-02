using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AddMessageKeyAadFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM ""SyncMessageKeys"") THEN
                        RAISE EXCEPTION 'AddMessageKeyAadFields requires an empty SyncMessageKeys table; no pre-plan04 row format exists to backfill/rewrap.';
                    END IF;
                END $$;
            ");

            migrationBuilder.AddColumn<string>(
                name: "ChatId",
                table: "SyncMessageKeys",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "FormatVersion",
                table: "SyncMessageKeys",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                table: "SyncMessageKeys",
                type: "character varying(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "");

            migrationBuilder.DropForeignKey(
                name: "FK_SyncMessageKeys_MessageId_SyncMessages_Id",
                table: "SyncMessageKeys");

            migrationBuilder.CreateIndex(
                name: "IX_SyncMessageKeys_ChatId_MessageId",
                table: "SyncMessageKeys",
                columns: new[] { "ChatId", "MessageId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_SyncMessageKeys_ChatId_MessageId_SyncMessages_ChatId_Id",
                table: "SyncMessageKeys",
                columns: new[] { "ChatId", "MessageId" },
                principalTable: "SyncMessages",
                principalColumns: new[] { "ChatId", "Id" },
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SyncMessageKeys_ChatId_MessageId_SyncMessages_ChatId_Id",
                table: "SyncMessageKeys");

            migrationBuilder.DropIndex(
                name: "IX_SyncMessageKeys_ChatId_MessageId",
                table: "SyncMessageKeys");

            migrationBuilder.AddForeignKey(
                name: "FK_SyncMessageKeys_MessageId_SyncMessages_Id",
                table: "SyncMessageKeys",
                column: "MessageId",
                principalTable: "SyncMessages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.DropColumn(
                name: "ChatId",
                table: "SyncMessageKeys");

            migrationBuilder.DropColumn(
                name: "FormatVersion",
                table: "SyncMessageKeys");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "SyncMessageKeys");
        }
    }
}
