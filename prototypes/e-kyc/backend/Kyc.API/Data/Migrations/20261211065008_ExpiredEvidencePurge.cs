using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class ExpiredEvidencePurge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ExpiredEvidencePurges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExpiredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ScheduledFor = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    LastAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ImagesDeleted = table.Column<int>(type: "int", nullable: false),
                    FilesMissing = table.Column<int>(type: "int", nullable: false),
                    LastFailure = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    HoldReason = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    HeldBy = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    HeldAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExpiredEvidencePurges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExpiredEvidencePurges_KycSessions_KycSessionId",
                        column: x => x.KycSessionId,
                        principalTable: "KycSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExpiredEvidencePurges_KycSessionId",
                table: "ExpiredEvidencePurges",
                column: "KycSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExpiredEvidencePurges_NextAttemptAt",
                table: "ExpiredEvidencePurges",
                column: "NextAttemptAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExpiredEvidencePurges");
        }
    }
}
