using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class DocumentOcr : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DocumentOcrResults",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    FrontEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BackEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ClassificationConfidence = table.Column<decimal>(type: "decimal(5,4)", precision: 5, scale: 4, nullable: false),
                    RecommendedAction = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Engine = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    EngineVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    IsMock = table.Column<bool>(type: "bit", nullable: false),
                    SchemaVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CatalogueVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    MaskingPolicyVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ReviewReasonsJson = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    RetryReasonsJson = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    WarningsJson = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    QualityJson = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: true),
                    PreprocessMs = table.Column<int>(type: "int", nullable: false),
                    OcrMs = table.Column<int>(type: "int", nullable: false),
                    ExtractionMs = table.Column<int>(type: "int", nullable: false),
                    TotalMs = table.Column<int>(type: "int", nullable: false),
                    IsCurrent = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentOcrResults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentOcrResults_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DocumentOcrFields",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentOcrResultId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FieldName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Label = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    DisplayValue = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    IsPrimaryIdentifier = table.Column<bool>(type: "bit", nullable: false),
                    IsMasked = table.Column<bool>(type: "bit", nullable: false),
                    Sensitivity = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    OcrConfidence = table.Column<decimal>(type: "decimal(5,4)", precision: 5, scale: 4, nullable: false),
                    ExtractionConfidence = table.Column<decimal>(type: "decimal(5,4)", precision: 5, scale: 4, nullable: false),
                    Band = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    ValidationStatus = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ValidationCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Required = table.Column<bool>(type: "bit", nullable: false),
                    Side = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: true),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentOcrFields", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentOcrFields_DocumentOcrResults_DocumentOcrResultId",
                        column: x => x.DocumentOcrResultId,
                        principalTable: "DocumentOcrResults",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RestrictedIdentifiers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentOcrResultId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FieldName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    DocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    KeyId = table.Column<byte[]>(type: "varbinary(8)", maxLength: 8, nullable: false),
                    Nonce = table.Column<byte[]>(type: "varbinary(12)", maxLength: 12, nullable: false),
                    Tag = table.Column<byte[]>(type: "varbinary(16)", maxLength: 16, nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "varbinary(256)", maxLength: 256, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestrictedIdentifiers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RestrictedIdentifiers_DocumentOcrResults_DocumentOcrResultId",
                        column: x => x.DocumentOcrResultId,
                        principalTable: "DocumentOcrResults",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrFields_DocumentOcrResultId_FieldName",
                table: "DocumentOcrFields",
                columns: new[] { "DocumentOcrResultId", "FieldName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrResults_KycSessionId_Attempt_FrontEvidenceId",
                table: "DocumentOcrResults",
                columns: new[] { "KycSessionId", "Attempt", "FrontEvidenceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrResults_KycSessionId_IsCurrent",
                table: "DocumentOcrResults",
                columns: new[] { "KycSessionId", "IsCurrent" });

            migrationBuilder.CreateIndex(
                name: "IX_RestrictedIdentifiers_DocumentOcrResultId_FieldName",
                table: "RestrictedIdentifiers",
                columns: new[] { "DocumentOcrResultId", "FieldName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestrictedIdentifiers_KycSessionId",
                table: "RestrictedIdentifiers",
                column: "KycSessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DocumentOcrFields");

            migrationBuilder.DropTable(
                name: "RestrictedIdentifiers");

            migrationBuilder.DropTable(
                name: "DocumentOcrResults");
        }
    }
}
