using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class SharedBookings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SharedBookings",
                columns: table => new
                {
                    Person = table.Column<string>(type: "TEXT", nullable: false),
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    Given = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SharedBookings", x => new { x.Person, x.Key });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SharedBookings");
        }
    }
}
