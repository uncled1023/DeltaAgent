using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Delta.Agent.Data.Migrations.Engine
{
    /// <inheritdoc />
    public partial class Phase4Intelligence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HealthConnectors",
                columns: table => new
                {
                    Connector = table.Column<string>(type: "TEXT", nullable: false),
                    LastSync = table.Column<string>(type: "TEXT", nullable: true),
                    Cursor = table.Column<string>(type: "TEXT", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HealthConnectors", x => x.Connector);
                });

            migrationBuilder.CreateTable(
                name: "HealthDays",
                columns: table => new
                {
                    Day = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    SleepMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    DeepMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    RemMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    SleepScore = table.Column<int>(type: "INTEGER", nullable: true),
                    BodyBatteryHigh = table.Column<int>(type: "INTEGER", nullable: true),
                    BodyBatteryLow = table.Column<int>(type: "INTEGER", nullable: true),
                    BodyBatteryNow = table.Column<int>(type: "INTEGER", nullable: true),
                    RestingHr = table.Column<int>(type: "INTEGER", nullable: true),
                    HrvStatus = table.Column<string>(type: "TEXT", nullable: true),
                    HrvMs = table.Column<double>(type: "REAL", nullable: true),
                    AvgStress = table.Column<int>(type: "INTEGER", nullable: true),
                    Steps = table.Column<int>(type: "INTEGER", nullable: true),
                    ActiveMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    ReadinessNote = table.Column<string>(type: "TEXT", nullable: false),
                    SourceSummaryJson = table.Column<string>(type: "TEXT", nullable: false),
                    Updated = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HealthDays", x => x.Day);
                });

            migrationBuilder.CreateTable(
                name: "HealthSamples",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Metric = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<double>(type: "REAL", nullable: false),
                    Unit = table.Column<string>(type: "TEXT", nullable: false),
                    RecordedAt = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HealthSamples", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HealthWorkouts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ExternalId = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    Start = table.Column<string>(type: "TEXT", nullable: false),
                    DurationMinutes = table.Column<double>(type: "REAL", nullable: false),
                    ActivityType = table.Column<string>(type: "TEXT", nullable: false),
                    DistanceMeters = table.Column<double>(type: "REAL", nullable: true),
                    AvgHr = table.Column<int>(type: "INTEGER", nullable: true),
                    Calories = table.Column<int>(type: "INTEGER", nullable: true),
                    TrainingLoad = table.Column<double>(type: "REAL", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HealthWorkouts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PersonRelations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PersonA = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    Relation = table.Column<string>(type: "TEXT", nullable: false),
                    PersonB = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Created = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonRelations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PersonStyles",
                columns: table => new
                {
                    Person = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    Warmth = table.Column<string>(type: "TEXT", nullable: false),
                    TypicalResponseNorm = table.Column<string>(type: "TEXT", nullable: false),
                    PreferredChannel = table.Column<string>(type: "TEXT", nullable: false),
                    SensitiveTopics = table.Column<string>(type: "TEXT", nullable: false),
                    WorkingHabits = table.Column<string>(type: "TEXT", nullable: false),
                    Updated = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PersonStyles", x => x.Person);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HealthSamples_Metric_RecordedAt",
                table: "HealthSamples",
                columns: new[] { "Metric", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_HealthWorkouts_Source_ExternalId",
                table: "HealthWorkouts",
                columns: new[] { "Source", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HealthWorkouts_Start",
                table: "HealthWorkouts",
                column: "Start");

            migrationBuilder.CreateIndex(
                name: "IX_PersonRelations_PersonA",
                table: "PersonRelations",
                column: "PersonA");

            migrationBuilder.CreateIndex(
                name: "IX_PersonRelations_PersonB",
                table: "PersonRelations",
                column: "PersonB");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HealthConnectors");

            migrationBuilder.DropTable(
                name: "HealthDays");

            migrationBuilder.DropTable(
                name: "HealthSamples");

            migrationBuilder.DropTable(
                name: "HealthWorkouts");

            migrationBuilder.DropTable(
                name: "PersonRelations");

            migrationBuilder.DropTable(
                name: "PersonStyles");
        }
    }
}
