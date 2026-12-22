using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class UsageByHour : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Hour",
                table: "UsageByJob",
                type: "INTEGER",
                nullable: false,
                defaultValue: -1);

            migrationBuilder.AddColumn<string>(
                name: "Engine",
                table: "UsageByJob",
                type: "TEXT",
                nullable: false,
                defaultValue: "Ollama");

            migrationBuilder.AddColumn<string>(
                name: "Effort",
                table: "UsageByJob",
                type: "TEXT",
                nullable: false,
                defaultValue: "None");

            migrationBuilder.AddColumn<long>(
                name: "CostNanos",
                table: "UsageByJob",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Searches",
                table: "UsageByJob",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            // What was counted before: only its day is known (hour -1), and its engine is told from its model (the phone only asked Claude).
            migrationBuilder.Sql("""UPDATE "UsageByJob" SET "Engine" = 'Claude', "Effort" = 'Unknown' WHERE "Model" LIKE 'claude%' OR "Job" = 'phone';""");

            migrationBuilder.DropPrimaryKey(
                name: "PK_UsageByJob",
                table: "UsageByJob");

            migrationBuilder.AddPrimaryKey(
                name: "PK_UsageByJob",
                table: "UsageByJob",
                columns: new[] { "Day", "Hour", "Job", "Engine", "Model", "Effort" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_UsageByJob",
                table: "UsageByJob");

            migrationBuilder.DropColumn(
                name: "Hour",
                table: "UsageByJob");

            migrationBuilder.DropColumn(
                name: "Engine",
                table: "UsageByJob");

            migrationBuilder.DropColumn(
                name: "Effort",
                table: "UsageByJob");

            migrationBuilder.DropColumn(
                name: "CostNanos",
                table: "UsageByJob");

            migrationBuilder.DropColumn(
                name: "Searches",
                table: "UsageByJob");

            migrationBuilder.AddPrimaryKey(
                name: "PK_UsageByJob",
                table: "UsageByJob",
                columns: new[] { "Day", "Job", "Model" });
        }
    }
}
