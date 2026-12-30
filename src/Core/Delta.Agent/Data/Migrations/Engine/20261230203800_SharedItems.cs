using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class SharedItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ShareKey",
                table: "Loops",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShareKey",
                table: "Captures",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Loops_ShareKey",
                table: "Loops",
                column: "ShareKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Captures_ShareKey",
                table: "Captures",
                column: "ShareKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Loops_ShareKey",
                table: "Loops");

            migrationBuilder.DropIndex(
                name: "IX_Captures_ShareKey",
                table: "Captures");

            migrationBuilder.DropColumn(
                name: "ShareKey",
                table: "Loops");

            migrationBuilder.DropColumn(
                name: "ShareKey",
                table: "Captures");
        }
    }
}
