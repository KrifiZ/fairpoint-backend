using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FairPoint.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class ArgumentDeletedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deleted_at",
                table: "arguments",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "deleted_at",
                table: "arguments");
        }
    }
}
