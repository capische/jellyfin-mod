using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JellyfinMod.Data.Migrations
{
    /// <summary>
    /// Each person's own Trakt sign-in with JellyfinMod's Trakt app (Phase 14, D186): the account, its state and the person's
    /// options, one row per Jellyfin user. The tokens stay in the secret store. One new table; nothing existing is rebuilt.
    /// </summary>
    public partial class TraktAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TraktAccounts",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TraktUsername = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    AvatarUrl = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    ProfileReadAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    TokenRef = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    RefreshAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    StateSince = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ConnectedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SendWatches = table.Column<bool>(type: "INTEGER", nullable: false),
                    BringWatches = table.Column<bool>(type: "INTEGER", nullable: false),
                    Scrobble = table.Column<bool>(type: "INTEGER", nullable: false),
                    MarkWatched = table.Column<bool>(type: "INTEGER", nullable: false),
                    MarkUnwatched = table.Column<bool>(type: "INTEGER", nullable: false),
                    SendMissing = table.Column<bool>(type: "INTEGER", nullable: false),
                    RemoveUnwatched = table.Column<bool>(type: "INTEGER", nullable: false),
                    ImportWatched = table.Column<bool>(type: "INTEGER", nullable: false),
                    ImportProgress = table.Column<bool>(type: "INTEGER", nullable: false),
                    ImportUnwatched = table.Column<bool>(type: "INTEGER", nullable: false),
                    Collection = table.Column<bool>(type: "INTEGER", nullable: false),
                    CollectionKeep = table.Column<bool>(type: "INTEGER", nullable: false),
                    CollectionDetails = table.Column<bool>(type: "INTEGER", nullable: false),
                    DetailedLogs = table.Column<bool>(type: "INTEGER", nullable: false),
                    ExcludedLibraryIds = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    LastSyncAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FirstSyncDone = table.Column<bool>(type: "INTEGER", nullable: false),
                    ImportStamps = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TraktAccounts", x => x.UserId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TraktAccounts");
        }
    }
}
