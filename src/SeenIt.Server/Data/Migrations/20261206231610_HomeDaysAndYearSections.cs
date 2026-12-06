using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SeenIt.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class HomeDaysAndYearSections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // New Home sections start switched off, for existing accounts too.
            foreach (var key in new[] { "w-30days", "w-year" })
                migrationBuilder.Sql($"UPDATE \"AspNetUsers\" SET \"HiddenHomeSections\" = array_append(\"HiddenHomeSections\", '{key}') WHERE NOT ('{key}' = ANY(\"HiddenHomeSections\"));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
