using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class FaceMatchAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FaceMatchAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PassportEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SelfieEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PassportEvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SelfieEvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    ReasonCodesJson = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    RecaptureTarget = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    PolicyVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ContractVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    DetectorId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ModelId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ModelVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ModelAvailable = table.Column<bool>(type: "bit", nullable: false),
                    ThresholdCalibrated = table.Column<bool>(type: "bit", nullable: false),
                    DurationMs = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FaceMatchAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FaceMatchAttempts_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_FaceMatchAttempts_IdempotencyKey",
                table: "FaceMatchAttempts",
                column: "IdempotencyKey",
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_FaceMatchAttempts_KycSessionId_CreatedAt",
                table: "FaceMatchAttempts",
                columns: new[] { "KycSessionId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FaceMatchAttempts");
        }
    }
}
