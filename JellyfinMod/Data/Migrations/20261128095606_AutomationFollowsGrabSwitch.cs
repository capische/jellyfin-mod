using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JellyfinMod.Data.Migrations
{
    /// <inheritdoc />
    public partial class AutomationFollowsGrabSwitch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ds.t21 dropped the "Allow grabs" switch: readiness alone gates a grab and automation keeps its own switch. A server
            // that had grabs switched off must not start automatic grabs after the upgrade, so its stored off carries over to
            // the automation switch, once (review P2-2, 2026-11-28; recorded as this migration). Nothing else changes.
            migrationBuilder.Sql("UPDATE AcquisitionSettings SET AutomationEnabled = 0 WHERE Enabled = 0 AND AutomationEnabled = 1;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("AutomationFollowsGrabSwitch is a forward-only migration.");
        }
    }
}
