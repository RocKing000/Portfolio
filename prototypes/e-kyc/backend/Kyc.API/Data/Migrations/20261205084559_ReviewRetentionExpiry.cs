using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReviewRetentionExpiry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReviewStatus",
                table: "KycSessions",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "NOT_REQUIRED");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "CapturedEvidence",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeletedBy",
                table: "CapturedEvidence",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeletionReason",
                table: "CapturedEvidence",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReviewRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Round = table.Column<int>(type: "int", nullable: false),
                    Action = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    RecaptureTarget = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Comment = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ApplicantMessage = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    ReviewerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ReviewerName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    StatusBefore = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    StatusAfter = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    OutcomeBefore = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    OutcomeAfter = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    IpAddress = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewRecords_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KycSessions_ReviewStatus_CompletedAt",
                table: "KycSessions",
                columns: new[] { "ReviewStatus", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_KycSessions_Status_UpdatedAt",
                table: "KycSessions",
                columns: new[] { "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CapturedEvidence_DeletedAt",
                table: "CapturedEvidence",
                column: "DeletedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRecords_KycSessionId_CreatedAt",
                table: "ReviewRecords",
                columns: new[] { "KycSessionId", "CreatedAt" });

            // Sessions already waiting for review (created by Phase 1) enter the new review queue.
            // Raw SQL is wrapped in EXEC so the idempotent script (dotnet ef migrations script --idempotent) stays valid:
            // CREATE TRIGGER must start its own batch, and the new column must not be bound at compile time.
            migrationBuilder.Sql("EXEC(N'UPDATE KycSessions SET ReviewStatus = ''PENDING'' WHERE Status = ''MANUAL_REVIEW'';');");

            // Append-only audit trails: any UPDATE or DELETE is rejected by the database itself.
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_ReviewRecords_AppendOnly] ON [ReviewRecords] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51001, ''ReviewRecords is append-only: review history cannot be changed or deleted.'', 1;
END');");
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_AdminAuditLogs_AppendOnly] ON [AdminAuditLogs] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51002, ''AdminAuditLogs is append-only: audit history cannot be changed or deleted.'', 1;
END');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_AdminAuditLogs_AppendOnly];");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_ReviewRecords_AppendOnly];");

            migrationBuilder.DropTable(
                name: "ReviewRecords");

            migrationBuilder.DropIndex(
                name: "IX_KycSessions_ReviewStatus_CompletedAt",
                table: "KycSessions");

            migrationBuilder.DropIndex(
                name: "IX_KycSessions_Status_UpdatedAt",
                table: "KycSessions");

            migrationBuilder.DropIndex(
                name: "IX_CapturedEvidence_DeletedAt",
                table: "CapturedEvidence");

            migrationBuilder.DropColumn(
                name: "ReviewStatus",
                table: "KycSessions");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "CapturedEvidence");

            migrationBuilder.DropColumn(
                name: "DeletedBy",
                table: "CapturedEvidence");

            migrationBuilder.DropColumn(
                name: "DeletionReason",
                table: "CapturedEvidence");
        }
    }
}
