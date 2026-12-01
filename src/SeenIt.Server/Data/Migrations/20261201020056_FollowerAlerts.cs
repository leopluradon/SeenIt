using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SeenIt.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class FollowerAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications");

            migrationBuilder.AddColumn<Guid>(
                name: "FromUserId",
                table: "Notifications",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_FromUserId",
                table: "Notifications",
                column: "FromUserId");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications",
                columns: new[] { "UserId", "Type", "TmdbId", "SeasonNumber", "EpisodeNumber", "RecommendationId", "WatchedRecommendationId", "PollId", "FromUserId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.AddForeignKey(
                name: "FK_Notifications_AspNetUsers_FromUserId",
                table: "Notifications",
                column: "FromUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Notifications_AspNetUsers_FromUserId",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_FromUserId",
                table: "Notifications");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "FromUserId",
                table: "Notifications");

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_UserId_Type_TmdbId_SeasonNumber_EpisodeNumber~",
                table: "Notifications",
                columns: new[] { "UserId", "Type", "TmdbId", "SeasonNumber", "EpisodeNumber", "RecommendationId", "WatchedRecommendationId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }
    }
}
