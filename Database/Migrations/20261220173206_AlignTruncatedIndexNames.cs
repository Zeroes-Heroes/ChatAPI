using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Database.Migrations
{
    /// <inheritdoc />
    public partial class AlignTruncatedIndexNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Snapshot-only correction: 20261109 created these indexes under their full names, which
            // PostgreSQL truncated to 63 characters, never under EF's "~" names the snapshot recorded.
            // The model now uses the 20261109 names, so the database needs no change.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
