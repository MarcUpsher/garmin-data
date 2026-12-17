using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Garmin.Data.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWatchWellness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WatchFitArchives",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Sha256 = table.Column<string>(type: "TEXT", nullable: false),
                    DeviceId = table.Column<string>(type: "TEXT", nullable: false),
                    RelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    SourceBytes = table.Column<byte[]>(type: "BLOB", nullable: false),
                    ArchivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ParserVersion = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchFitArchives", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WatchMeasurements",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DeviceId = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Channel = table.Column<string>(type: "TEXT", nullable: false),
                    TimestampUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    TimestampLocal = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CalendarDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    IsDayEnd = table.Column<bool>(type: "INTEGER", nullable: false),
                    Value = table.Column<double>(type: "REAL", nullable: false),
                    SecondaryValue = table.Column<double>(type: "REAL", nullable: true),
                    ArchiveId = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchMeasurements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WatchMeasurements_WatchFitArchives_ArchiveId",
                        column: x => x.ArchiveId,
                        principalTable: "WatchFitArchives",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WatchFitArchives_DeviceId_RelativePath_Sha256",
                table: "WatchFitArchives",
                columns: new[] { "DeviceId", "RelativePath", "Sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WatchMeasurements_ArchiveId",
                table: "WatchMeasurements",
                column: "ArchiveId");

            migrationBuilder.CreateIndex(
                name: "IX_WatchMeasurements_DeviceId_Kind_Channel_TimestampUtc_CalendarDate",
                table: "WatchMeasurements",
                columns: new[] { "DeviceId", "Kind", "Channel", "TimestampUtc", "CalendarDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WatchMeasurements_Kind_CalendarDate",
                table: "WatchMeasurements",
                columns: new[] { "Kind", "CalendarDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WatchMeasurements");

            migrationBuilder.DropTable(
                name: "WatchFitArchives");
        }
    }
}
