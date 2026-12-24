using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AddMembershipStartAndMasterKeyCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "StartedAtChangeSequence",
                table: "SyncMemberships",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SyncMasterKeyChecks",
                columns: table => new
                {
                    Version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    Tag = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SyncMasterKeyChecks", x => x.Version);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_SyncMemberships_StartedAtChangeSequence_Positive",
                table: "SyncMemberships",
                sql: "\"StartedAtChangeSequence\" > 0");

            // Kind 6 = MembershipEvent, MembershipEventKind 0 = Added. Members added by one change share its
            // time and take its first position. A stint whose addition is no longer journaled stays NULL.
            migrationBuilder.Sql("""
                UPDATE "SyncMemberships" m SET "StartedAtChangeSequence" = added."Start"
                FROM (
                    SELECT "ReferenceId", MIN("ChangeSequence") OVER (PARTITION BY "ChatId", "OccurredAtUtc") AS "Start"
                    FROM "SyncChatChanges"
                    WHERE "Kind" = 6 AND "MembershipEventKind" = 0
                ) added
                WHERE added."ReferenceId" = m."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SyncMasterKeyChecks");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SyncMemberships_StartedAtChangeSequence_Positive",
                table: "SyncMemberships");

            migrationBuilder.DropColumn(
                name: "StartedAtChangeSequence",
                table: "SyncMemberships");
        }
    }
}
