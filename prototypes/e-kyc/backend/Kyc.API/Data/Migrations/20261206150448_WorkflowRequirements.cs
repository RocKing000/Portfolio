using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class WorkflowRequirements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "UsesRequirements",
                table: "WorkflowVersions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsDefault",
                table: "WorkflowDefinitions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "RequirementKey",
                table: "DocumentOcrResults",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequirementKey",
                table: "CapturedEvidence",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SideKey",
                table: "CapturedEvidence",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SessionRequirementProgress",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequirementKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SideKey = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ExpectedDocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    AttemptsUsed = table.Column<int>(type: "int", nullable: false),
                    CurrentEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LastReasonCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionRequirementProgress", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SessionRequirementProgress_CapturedEvidence_CurrentEvidenceId",
                        column: x => x.CurrentEvidenceId,
                        principalTable: "CapturedEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SessionRequirementProgress_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowRequirements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkflowVersionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Key = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    DocumentType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    IsRequired = table.Column<bool>(type: "bit", nullable: false),
                    DisplayOrder = table.Column<int>(type: "int", nullable: false),
                    Instructions = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    AlternativeGroup = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    MinOcrConfidence = table.Column<decimal>(type: "decimal(5,4)", precision: 5, scale: 4, nullable: true),
                    MinImageQuality = table.Column<decimal>(type: "decimal(5,4)", precision: 5, scale: 4, nullable: true),
                    RecaptureAllowed = table.Column<bool>(type: "bit", nullable: false),
                    MaxAttempts = table.Column<int>(type: "int", nullable: false),
                    OcrProfile = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    RequiredFieldsJson = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    ValidationPolicy = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowRequirements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkflowRequirements_WorkflowVersions_WorkflowVersionId",
                        column: x => x.WorkflowVersionId,
                        principalTable: "WorkflowVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowRequirementSides",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequirementId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SideKey = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Label = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Instruction = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    IsRequired = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowRequirementSides", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkflowRequirementSides_WorkflowRequirements_RequirementId",
                        column: x => x.RequirementId,
                        principalTable: "WorkflowRequirements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SessionRequirementProgress_CurrentEvidenceId",
                table: "SessionRequirementProgress",
                column: "CurrentEvidenceId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionRequirementProgress_KycSessionId_RequirementKey_SideKey",
                table: "SessionRequirementProgress",
                columns: new[] { "KycSessionId", "RequirementKey", "SideKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRequirements_WorkflowVersionId_DisplayOrder",
                table: "WorkflowRequirements",
                columns: new[] { "WorkflowVersionId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRequirements_WorkflowVersionId_Key",
                table: "WorkflowRequirements",
                columns: new[] { "WorkflowVersionId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRequirementSides_RequirementId_Sequence",
                table: "WorkflowRequirementSides",
                columns: new[] { "RequirementId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRequirementSides_RequirementId_SideKey",
                table: "WorkflowRequirementSides",
                columns: new[] { "RequirementId", "SideKey" },
                unique: true);

            // Explicit mapping of the existing seeded workflow: it stays the default and, having no requirement rows, keeps the legacy capture.
            migrationBuilder.Sql(
                "EXEC(N'UPDATE [WorkflowDefinitions] SET [IsDefault] = 1 WHERE [Code] = N''STANDARD_KYC'' AND NOT EXISTS (SELECT 1 FROM [WorkflowDefinitions] WHERE [IsDefault] = 1);');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SessionRequirementProgress");

            migrationBuilder.DropTable(
                name: "WorkflowRequirementSides");

            migrationBuilder.DropTable(
                name: "WorkflowRequirements");

            migrationBuilder.DropColumn(
                name: "UsesRequirements",
                table: "WorkflowVersions");

            migrationBuilder.DropColumn(
                name: "IsDefault",
                table: "WorkflowDefinitions");

            migrationBuilder.DropColumn(
                name: "RequirementKey",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "RequirementKey",
                table: "CapturedEvidence");

            migrationBuilder.DropColumn(
                name: "SideKey",
                table: "CapturedEvidence");
        }
    }
}
