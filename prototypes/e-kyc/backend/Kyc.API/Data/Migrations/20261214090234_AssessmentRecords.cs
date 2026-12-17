using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class AssessmentRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InjectionSignals",
                table: "LivenessAttempts",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PadSimulated",
                table: "LivenessAttempts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "AssessmentRecords",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AssessmentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Type = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    SubjectKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    RequirementKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    DocumentKind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    PageKey = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FieldKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Mandatory = table.Column<bool>(type: "bit", nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ReasonCategory = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    ReasonCode = table.Column<string>(type: "nvarchar(96)", maxLength: 96, nullable: false),
                    Explanation = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    EvidenceRefsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Source = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ProviderRefJson = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    MethodId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    RuleVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    PolicyVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ConfigurationVersion = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AssessedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CorrelationId = table.Column<string>(type: "nvarchar(96)", maxLength: 96, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssessmentRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AssessmentRecords_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AssessmentRecords_AssessmentId",
                table: "AssessmentRecords",
                column: "AssessmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AssessmentRecords_KycSessionId_SubjectKey_Revision",
                table: "AssessmentRecords",
                columns: new[] { "KycSessionId", "SubjectKey", "Revision" },
                unique: true);

            // Append-only, as for decision events: a changed result is a new revision, never an edit.
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_AssessmentRecords_AppendOnly] ON [AssessmentRecords] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51005, ''AssessmentRecords is append-only: a changed result is a new revision.'', 1;
END');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_AssessmentRecords_AppendOnly];");

            migrationBuilder.DropTable(
                name: "AssessmentRecords");

            migrationBuilder.DropColumn(
                name: "InjectionSignals",
                table: "LivenessAttempts");

            migrationBuilder.DropColumn(
                name: "PadSimulated",
                table: "LivenessAttempts");
        }
    }
}
