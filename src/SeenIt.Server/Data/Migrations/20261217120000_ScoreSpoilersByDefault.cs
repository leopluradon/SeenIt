using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SeenIt.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class ScoreSpoilersByDefault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Scores and other people's ratings blur on things you haven't watched: now the default, for everyone.
            // (Accounts with no saved preferences get it from UserPrefs.Default.)
            migrationBuilder.Sql("UPDATE \"AspNetUsers\" SET \"PrefsJson\" = jsonb_set(\"PrefsJson\"::jsonb, '{scoreSpoilers}', '\"Unwatched\"')::text WHERE \"PrefsJson\" LIKE '{%';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
