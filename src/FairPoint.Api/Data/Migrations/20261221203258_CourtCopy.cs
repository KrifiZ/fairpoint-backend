using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FairPoint.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CourtCopy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "share_token",
                table: "court_cases",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<JsonDocument>(
                name: "verdict",
                table: "court_cases",
                type: "jsonb",
                nullable: false);

            migrationBuilder.CreateIndex(
                name: "ix_votes_case_id_created_at",
                table: "votes",
                columns: new[] { "case_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_votes_user_id",
                table: "votes",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_votes_case_id_created_at",
                table: "votes");

            migrationBuilder.DropIndex(
                name: "ix_votes_user_id",
                table: "votes");

            migrationBuilder.DropColumn(
                name: "verdict",
                table: "court_cases");

            migrationBuilder.AlterColumn<string>(
                name: "share_token",
                table: "court_cases",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
