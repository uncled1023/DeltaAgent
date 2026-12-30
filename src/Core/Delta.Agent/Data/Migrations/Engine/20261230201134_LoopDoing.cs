using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class LoopDoing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Did",
                table: "Loops",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "Doer",
                table: "Loops",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Doing",
                table: "Loops",
                type: "TEXT",
                nullable: false,
                defaultValue: "either");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Did",
                table: "Loops");

            migrationBuilder.DropColumn(
                name: "Doer",
                table: "Loops");

            migrationBuilder.DropColumn(
                name: "Doing",
                table: "Loops");
        }
    }
}
