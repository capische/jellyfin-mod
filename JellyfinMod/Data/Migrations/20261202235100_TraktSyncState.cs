using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JellyfinMod.Data.Migrations
{
    /// <summary>
    /// Phase 14 T2: each person's sync state (counts of the last sync, its error, the next automatic sync and the failures in a
    /// row) as columns of TraktAccounts. Columns added with defaults; nothing existing is rebuilt.
    /// </summary>
    public partial class TraktSyncState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LastSyncBrought",
                table: "TraktAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "LastSyncError",
                table: "TraktAccounts",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LastSyncSent",
                table: "TraktAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextSyncAt",
                table: "TraktAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SyncFailures",
                table: "TraktAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastSyncBrought",
                table: "TraktAccounts");

            migrationBuilder.DropColumn(
                name: "LastSyncError",
                table: "TraktAccounts");

            migrationBuilder.DropColumn(
                name: "LastSyncSent",
                table: "TraktAccounts");

            migrationBuilder.DropColumn(
                name: "NextSyncAt",
                table: "TraktAccounts");

            migrationBuilder.DropColumn(
                name: "SyncFailures",
                table: "TraktAccounts");
        }
    }
}
