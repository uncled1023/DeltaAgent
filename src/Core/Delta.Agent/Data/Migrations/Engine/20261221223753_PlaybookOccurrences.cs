using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class PlaybookOccurrences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Occurrence",
                table: "PlaybookRuns",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_PlaybookRuns_PlaybookId_Occurrence",
                table: "PlaybookRuns",
                columns: new[] { "PlaybookId", "Occurrence" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PlaybookRuns_PlaybookId_Occurrence",
                table: "PlaybookRuns");

            migrationBuilder.DropColumn(
                name: "Occurrence",
                table: "PlaybookRuns");
        }
    }
}
