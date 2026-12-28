using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JellyfinMod.Data.Migrations
{
    /// <inheritdoc />
    public partial class ItemLookupIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_RetentionOperations_JellyfinItemId",
                table: "RetentionOperations",
                column: "JellyfinItemId");

            migrationBuilder.CreateIndex(
                name: "IX_Episodes_JellyfinItemId",
                table: "Episodes",
                column: "JellyfinItemId");

            migrationBuilder.CreateIndex(
                name: "IX_EpisodeBindings_OwnerItemId",
                table: "EpisodeBindings",
                column: "OwnerItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RetentionOperations_JellyfinItemId",
                table: "RetentionOperations");

            migrationBuilder.DropIndex(
                name: "IX_Episodes_JellyfinItemId",
                table: "Episodes");

            migrationBuilder.DropIndex(
                name: "IX_EpisodeBindings_OwnerItemId",
                table: "EpisodeBindings");
        }
    }
}
