using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Delta
{
    /// <inheritdoc />
    public partial class ShareUntil : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "Until",
                table: "Shares",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Without",
                table: "Shares",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "WithoutUntil",
                table: "Shares",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Until",
                table: "Shares");

            migrationBuilder.DropColumn(
                name: "Without",
                table: "Shares");

            migrationBuilder.DropColumn(
                name: "WithoutUntil",
                table: "Shares");
        }
    }
}
