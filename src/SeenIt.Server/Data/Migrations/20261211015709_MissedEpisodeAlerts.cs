using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SeenIt.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class MissedEpisodeAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MissedAt",
                table: "Notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications",
                columns: new[] { "UserId", "Type", "TmdbId", "SeasonNumber", "EpisodeNumber", "RecommendationId", "WatchedRecommendationId", "PollId", "FromUserId", "Kind" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "MissedAt",
                table: "Notifications");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications",
                columns: new[] { "UserId", "Type", "TmdbId", "SeasonNumber", "EpisodeNumber", "RecommendationId", "WatchedRecommendationId", "PollId", "FromUserId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }
    }
}
