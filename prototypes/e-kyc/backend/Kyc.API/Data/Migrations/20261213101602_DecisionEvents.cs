using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class DecisionEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DecisionEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    EventId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    CheckType = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    RequirementKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    PageKey = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Outcome = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    ReasonCategory = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    Explanation = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    EvidenceRefsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ActorType = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ActorId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    PolicyVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    WorkflowVersion = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ProviderRefJson = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    PreviousState = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    ResultingState = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    ReviewerComment = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    SecondApproverId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CorrectsEventId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DecisionEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DecisionEvents_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DecisionEvents_EventId",
                table: "DecisionEvents",
                column: "EventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DecisionEvents_KycSessionId_Id",
                table: "DecisionEvents",
                columns: new[] { "KycSessionId", "Id" });

            // Append-only (decision D5): any UPDATE or DELETE is rejected by the database itself. EXEC keeps the
            // idempotent script valid: CREATE TRIGGER must start its own batch.
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_DecisionEvents_AppendOnly] ON [DecisionEvents] AFTER UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    THROW 51004, ''DecisionEvents is append-only: a correction is a new event.'', 1;
END');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_DecisionEvents_AppendOnly];");

            migrationBuilder.DropTable(
                name: "DecisionEvents");
        }
    }
}
