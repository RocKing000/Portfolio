using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class DocumentRouting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CompatibilityContract",
                table: "WorkflowVersions",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoutingMode",
                table: "WorkflowVersions",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RouteSelectionId",
                table: "SessionRequirementProgress",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IdentificationAttemptId",
                table: "DocumentOcrResults",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RouteSelectionId",
                table: "DocumentOcrResults",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IdentificationAttemptId",
                table: "CapturedEvidence",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RouteSelectionId",
                table: "CapturedEvidence",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CaptureRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    RequestHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Operation = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    EvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RouteSelectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ResponseStatus = table.Column<int>(type: "int", nullable: false),
                    ResponseJson = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CaptureRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CaptureRequests_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DocumentIdentificationAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequirementKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    EvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EvidenceSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    AttemptSeq = table.Column<int>(type: "int", nullable: false),
                    Operation = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ContextSelectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    IsCompleted = table.Column<bool>(type: "bit", nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    TechnicalFailure = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    DocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    PageRole = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    TypeBasis = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: true),
                    RoleBasis = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Confidence = table.Column<decimal>(type: "decimal(5,4)", precision: 5, scale: 4, nullable: true),
                    CatalogueVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    RuleSetVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    PolicyVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    PolicyCalibrated = table.Column<bool>(type: "bit", nullable: false),
                    Provider = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SnapshotHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    RouteCatalogueVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    RouteCatalogueHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    RequestBodySha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    RequestNonce = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ResponseMac = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentIdentificationAttempts", x => x.Id);
                    table.CheckConstraint("CK_DocumentIdentificationAttempts_Kind", "([IsCompleted] = 1 AND [Outcome] IS NOT NULL AND [TechnicalFailure] IS NULL) OR ([IsCompleted] = 0 AND [Outcome] IS NULL AND [TechnicalFailure] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_DocumentIdentificationAttempts_CapturedEvidence_EvidenceId",
                        column: x => x.EvidenceId,
                        principalTable: "CapturedEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DocumentIdentificationAttempts_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DocumentRouteSelections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequirementKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Seq = table.Column<int>(type: "int", nullable: false),
                    PrevSeq = table.Column<int>(type: "int", nullable: true),
                    SupersedesSelectionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    DocumentType = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    IdentificationAttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PrimaryEvidenceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Operation = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentRouteSelections", x => x.Id);
                    table.UniqueConstraint("AK_DocumentRouteSelections_KycSessionId_RequirementKey_Id_Seq", x => new { x.KycSessionId, x.RequirementKey, x.Id, x.Seq });
                    table.UniqueConstraint("AK_DocumentRouteSelections_KycSessionId_RequirementKey_Seq", x => new { x.KycSessionId, x.RequirementKey, x.Seq });
                    table.CheckConstraint("CK_DocumentRouteSelections_Chain", "([Seq] = 1 AND [PrevSeq] IS NULL AND [SupersedesSelectionId] IS NULL) OR ([Seq] > 1 AND [PrevSeq] = [Seq] - 1 AND [SupersedesSelectionId] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_DocumentRouteSelections_CapturedEvidence_PrimaryEvidenceId",
                        column: x => x.PrimaryEvidenceId,
                        principalTable: "CapturedEvidence",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DocumentRouteSelections_DocumentIdentificationAttempts_IdentificationAttemptId",
                        column: x => x.IdentificationAttemptId,
                        principalTable: "DocumentIdentificationAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DocumentRouteSelections_DocumentRouteSelections_KycSessionId_RequirementKey_SupersedesSelectionId_PrevSeq",
                        columns: x => new { x.KycSessionId, x.RequirementKey, x.SupersedesSelectionId, x.PrevSeq },
                        principalTable: "DocumentRouteSelections",
                        principalColumns: new[] { "KycSessionId", "RequirementKey", "Id", "Seq" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DocumentRouteSelections_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SessionRequirementProgress_RouteSelectionId",
                table: "SessionRequirementProgress",
                column: "RouteSelectionId");

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrResults_IdentificationAttemptId",
                table: "DocumentOcrResults",
                column: "IdentificationAttemptId");

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrResults_RouteSelectionId",
                table: "DocumentOcrResults",
                column: "RouteSelectionId");

            migrationBuilder.CreateIndex(
                name: "IX_CapturedEvidence_IdentificationAttemptId",
                table: "CapturedEvidence",
                column: "IdentificationAttemptId");

            migrationBuilder.CreateIndex(
                name: "IX_CapturedEvidence_RouteSelectionId",
                table: "CapturedEvidence",
                column: "RouteSelectionId");

            migrationBuilder.CreateIndex(
                name: "IX_CaptureRequests_SessionKey",
                table: "CaptureRequests",
                columns: new[] { "KycSessionId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentIdentificationAttempts_EvidenceId_AttemptSeq",
                table: "DocumentIdentificationAttempts",
                columns: new[] { "EvidenceId", "AttemptSeq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentIdentificationAttempts_KycSessionId_RequirementKey_CreatedAt",
                table: "DocumentIdentificationAttempts",
                columns: new[] { "KycSessionId", "RequirementKey", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentIdentificationAttempts_OneCompleted",
                table: "DocumentIdentificationAttempts",
                column: "EvidenceId",
                unique: true,
                filter: "[IsCompleted] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_DocumentRouteSelections_KycSessionId_RequirementKey_SupersedesSelectionId_PrevSeq",
                table: "DocumentRouteSelections",
                columns: new[] { "KycSessionId", "RequirementKey", "SupersedesSelectionId", "PrevSeq" });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentRouteSelections_OnePerAttempt",
                table: "DocumentRouteSelections",
                column: "IdentificationAttemptId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentRouteSelections_OneSuccessor",
                table: "DocumentRouteSelections",
                columns: new[] { "KycSessionId", "RequirementKey", "SupersedesSelectionId" },
                unique: true,
                filter: "[SupersedesSelectionId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DocumentRouteSelections_PrimaryEvidenceId",
                table: "DocumentRouteSelections",
                column: "PrimaryEvidenceId");

            migrationBuilder.AddForeignKey(
                name: "FK_CapturedEvidence_DocumentIdentificationAttempts_IdentificationAttemptId",
                table: "CapturedEvidence",
                column: "IdentificationAttemptId",
                principalTable: "DocumentIdentificationAttempts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CapturedEvidence_DocumentRouteSelections_RouteSelectionId",
                table: "CapturedEvidence",
                column: "RouteSelectionId",
                principalTable: "DocumentRouteSelections",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentOcrResults_DocumentIdentificationAttempts_IdentificationAttemptId",
                table: "DocumentOcrResults",
                column: "IdentificationAttemptId",
                principalTable: "DocumentIdentificationAttempts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DocumentOcrResults_DocumentRouteSelections_RouteSelectionId",
                table: "DocumentOcrResults",
                column: "RouteSelectionId",
                principalTable: "DocumentRouteSelections",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SessionRequirementProgress_DocumentRouteSelections_RouteSelectionId",
                table: "SessionRequirementProgress",
                column: "RouteSelectionId",
                principalTable: "DocumentRouteSelections",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Append-only, as the review and audit tables are: the database itself rejects any UPDATE or DELETE.
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_DocumentRouteSelections_AppendOnly] ON [DocumentRouteSelections] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51010, ''DocumentRouteSelections is append-only: route selections cannot be changed or deleted.'', 1;
END');");
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_DocumentIdentificationAttempts_AppendOnly] ON [DocumentIdentificationAttempts] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51011, ''DocumentIdentificationAttempts is append-only: identification attempts cannot be changed or deleted.'', 1;
END');");
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_CaptureRequests_AppendOnly] ON [CaptureRequests] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51012, ''CaptureRequests is append-only: capture request records cannot be changed or deleted.'', 1;
END');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_CaptureRequests_AppendOnly];");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_DocumentIdentificationAttempts_AppendOnly];");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_DocumentRouteSelections_AppendOnly];");

            migrationBuilder.DropForeignKey(
                name: "FK_CapturedEvidence_DocumentIdentificationAttempts_IdentificationAttemptId",
                table: "CapturedEvidence");

            migrationBuilder.DropForeignKey(
                name: "FK_CapturedEvidence_DocumentRouteSelections_RouteSelectionId",
                table: "CapturedEvidence");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentOcrResults_DocumentIdentificationAttempts_IdentificationAttemptId",
                table: "DocumentOcrResults");

            migrationBuilder.DropForeignKey(
                name: "FK_DocumentOcrResults_DocumentRouteSelections_RouteSelectionId",
                table: "DocumentOcrResults");

            migrationBuilder.DropForeignKey(
                name: "FK_SessionRequirementProgress_DocumentRouteSelections_RouteSelectionId",
                table: "SessionRequirementProgress");

            migrationBuilder.DropTable(
                name: "CaptureRequests");

            migrationBuilder.DropTable(
                name: "DocumentRouteSelections");

            migrationBuilder.DropTable(
                name: "DocumentIdentificationAttempts");

            migrationBuilder.DropIndex(
                name: "IX_SessionRequirementProgress_RouteSelectionId",
                table: "SessionRequirementProgress");

            migrationBuilder.DropIndex(
                name: "IX_DocumentOcrResults_IdentificationAttemptId",
                table: "DocumentOcrResults");

            migrationBuilder.DropIndex(
                name: "IX_DocumentOcrResults_RouteSelectionId",
                table: "DocumentOcrResults");

            migrationBuilder.DropIndex(
                name: "IX_CapturedEvidence_IdentificationAttemptId",
                table: "CapturedEvidence");

            migrationBuilder.DropIndex(
                name: "IX_CapturedEvidence_RouteSelectionId",
                table: "CapturedEvidence");

            migrationBuilder.DropColumn(
                name: "CompatibilityContract",
                table: "WorkflowVersions");

            migrationBuilder.DropColumn(
                name: "RoutingMode",
                table: "WorkflowVersions");

            migrationBuilder.DropColumn(
                name: "RouteSelectionId",
                table: "SessionRequirementProgress");

            migrationBuilder.DropColumn(
                name: "IdentificationAttemptId",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "RouteSelectionId",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "IdentificationAttemptId",
                table: "CapturedEvidence");

            migrationBuilder.DropColumn(
                name: "RouteSelectionId",
                table: "CapturedEvidence");
        }
    }
}
