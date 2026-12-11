using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class ShadowImageQualityComparison : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ImageQualityComparisons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ImplementationVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ConfigVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    StatusCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ShadowTaskId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    BaselineJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ShadowJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DifferencesJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ShadowEvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ShadowImplementationVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ShadowConfigVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    BaselineStartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    BaselineCompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    BaselineDurationMs = table.Column<int>(type: "int", nullable: false),
                    ShadowStartedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ShadowCompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ShadowDurationMs = table.Column<int>(type: "int", nullable: true),
                    QueueDelayMs = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ComparedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImageQualityComparisons", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ImageQualityComparisons_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ImageQualityComparisons_EvidenceId_ImplementationVersion_ConfigVersion",
                table: "ImageQualityComparisons",
                columns: new[] { "EvidenceId", "ImplementationVersion", "ConfigVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ImageQualityComparisons_KycSessionId",
                table: "ImageQualityComparisons",
                column: "KycSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_ImageQualityComparisons_ShadowTaskId",
                table: "ImageQualityComparisons",
                column: "ShadowTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_ImageQualityComparisons_Status_CreatedAt",
                table: "ImageQualityComparisons",
                columns: new[] { "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ImageQualityComparisons");
        }
    }
}
