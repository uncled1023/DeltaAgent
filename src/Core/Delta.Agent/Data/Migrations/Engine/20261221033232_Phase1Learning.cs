using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class Phase1Learning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Active",
                table: "SpecialistNotes",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<long>(
                name: "SupersededById",
                table: "SpecialistNotes",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ValidUntil",
                table: "SpecialistNotes",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Active",
                table: "ProfileFacts",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<long>(
                name: "SupersededById",
                table: "ProfileFacts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ValidFrom",
                table: "ProfileFacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ValidUntil",
                table: "ProfileFacts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SupersededById",
                table: "PersonNotes",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ValidUntil",
                table: "PersonNotes",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CurationRuns",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Time = table.Column<string>(type: "TEXT", nullable: false),
                    FactsSuperseded = table.Column<int>(type: "INTEGER", nullable: false),
                    LessonsProposed = table.Column<int>(type: "INTEGER", nullable: false),
                    NotesRetired = table.Column<int>(type: "INTEGER", nullable: false),
                    PersonNotesSuperseded = table.Column<int>(type: "INTEGER", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", nullable: false),
                    DetailJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CurationRuns", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CurationRuns");

            migrationBuilder.DropColumn(
                name: "Active",
                table: "SpecialistNotes");

            migrationBuilder.DropColumn(
                name: "SupersededById",
                table: "SpecialistNotes");

            migrationBuilder.DropColumn(
                name: "ValidUntil",
                table: "SpecialistNotes");

            migrationBuilder.DropColumn(
                name: "Active",
                table: "ProfileFacts");

            migrationBuilder.DropColumn(
                name: "SupersededById",
                table: "ProfileFacts");

            migrationBuilder.DropColumn(
                name: "ValidFrom",
                table: "ProfileFacts");

            migrationBuilder.DropColumn(
                name: "ValidUntil",
                table: "ProfileFacts");

            migrationBuilder.DropColumn(
                name: "SupersededById",
                table: "PersonNotes");

            migrationBuilder.DropColumn(
                name: "ValidUntil",
                table: "PersonNotes");
        }
    }
}
