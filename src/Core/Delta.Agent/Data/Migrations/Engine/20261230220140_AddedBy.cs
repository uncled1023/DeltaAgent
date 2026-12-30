using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class AddedBy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AddedBy",
                table: "ShoppingItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddedBy",
                table: "Loops",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddedBy",
                table: "Captures",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AddedBy",
                table: "ShoppingItems");

            migrationBuilder.DropColumn(
                name: "AddedBy",
                table: "Loops");

            migrationBuilder.DropColumn(
                name: "AddedBy",
                table: "Captures");
        }
    }
}
