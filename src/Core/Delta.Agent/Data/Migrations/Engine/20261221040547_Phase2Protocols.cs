using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class Phase2Protocols : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ComputeRouteRules",
                columns: table => new
                {
                    Domain = table.Column<string>(type: "TEXT", nullable: false),
                    ModelTier = table.Column<string>(type: "TEXT", nullable: false),
                    Effort = table.Column<string>(type: "TEXT", nullable: false),
                    SuccessCount = table.Column<int>(type: "INTEGER", nullable: false),
                    FrictionCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Updated = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComputeRouteRules", x => x.Domain);
                });

            migrationBuilder.CreateTable(
                name: "ComputeTurnOutcomes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    At = table.Column<string>(type: "TEXT", nullable: false),
                    Domain = table.Column<string>(type: "TEXT", nullable: false),
                    Model = table.Column<string>(type: "TEXT", nullable: false),
                    Effort = table.Column<string>(type: "TEXT", nullable: false),
                    Stretched = table.Column<bool>(type: "INTEGER", nullable: false),
                    CutOff = table.Column<bool>(type: "INTEGER", nullable: false),
                    ToolErrors = table.Column<int>(type: "INTEGER", nullable: false),
                    ElapsedMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Tokens = table.Column<long>(type: "INTEGER", nullable: false),
                    MessageId = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComputeTurnOutcomes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LearnedToolPhrases",
                columns: table => new
                {
                    Phrase = table.Column<string>(type: "TEXT", nullable: false),
                    ToolName = table.Column<string>(type: "TEXT", nullable: false),
                    Hits = table.Column<int>(type: "INTEGER", nullable: false),
                    LastSeen = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LearnedToolPhrases", x => new { x.Phrase, x.ToolName });
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComputeTurnOutcomes_At",
                table: "ComputeTurnOutcomes",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_ComputeTurnOutcomes_Domain_At",
                table: "ComputeTurnOutcomes",
                columns: new[] { "Domain", "At" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComputeRouteRules");

            migrationBuilder.DropTable(
                name: "ComputeTurnOutcomes");

            migrationBuilder.DropTable(
                name: "LearnedToolPhrases");
        }
    }
}
