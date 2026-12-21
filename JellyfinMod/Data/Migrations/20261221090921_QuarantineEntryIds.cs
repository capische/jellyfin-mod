using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JellyfinMod.Data.Migrations
{
    /// <inheritdoc />
    public partial class QuarantineEntryIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "QuarantineEntryId",
                table: "RetentionOperations",
                type: "TEXT",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            // Forward-only like the other migrations (RET-R3): dropping the column would lose every recorded quarantine entry id and
            // leave those entries unclaimable. The rollback is the database backup taken before the deploy.
            throw new NotSupportedException(
                "QuarantineEntryIds is forward-only. Roll back by restoring the database backup taken before the deploy.");
    }
}
