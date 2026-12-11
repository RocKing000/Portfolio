using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class DocumentFaceComparisons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "PadMinimum",
                table: "LivenessAttempts",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "PadScore",
                table: "LivenessAttempts",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PadThresholdVersion",
                table: "LivenessAttempts",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DocumentPortraits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    DocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SourceKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    PortraitEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PortraitEvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    ReasonCode = table.Column<string>(type: "nvarchar(48)", maxLength: 48, nullable: true),
                    DetectorId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ExtractorVersion = table.Column<string>(type: "nvarchar(48)", maxLength: 48, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentPortraits", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "FaceComparisons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    DocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    PortraitId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DocumentEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DocumentEvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SelfieEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SelfieEvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    ReasonCode = table.Column<string>(type: "nvarchar(48)", maxLength: 48, nullable: false),
                    Score = table.Column<double>(type: "float", nullable: true),
                    Threshold = table.Column<double>(type: "float", nullable: true),
                    ThresholdVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ModelId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ModelVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    PolicyVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ContractVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IsCurrent = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FaceComparisons", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentPortraits_KycSessionId_SourceKey",
                table: "DocumentPortraits",
                columns: new[] { "KycSessionId", "SourceKey" });

            migrationBuilder.CreateIndex(
                name: "IX_FaceComparisons_IdempotencyKey",
                table: "FaceComparisons",
                column: "IdempotencyKey",
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_FaceComparisons_KycSessionId_IsCurrent",
                table: "FaceComparisons",
                columns: new[] { "KycSessionId", "IsCurrent" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DocumentPortraits");

            migrationBuilder.DropTable(
                name: "FaceComparisons");

            migrationBuilder.DropColumn(
                name: "PadMinimum",
                table: "LivenessAttempts");

            migrationBuilder.DropColumn(
                name: "PadScore",
                table: "LivenessAttempts");

            migrationBuilder.DropColumn(
                name: "PadThresholdVersion",
                table: "LivenessAttempts");
        }
    }
}
