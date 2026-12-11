using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class OcrFullTextAndStatuses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RawPurgeOnDecision",
                table: "KycSessions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "FieldNotesJson",
                table: "DocumentOcrResults",
                type: "nvarchar(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RegistryVersion",
                table: "DocumentOcrResults",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CandidatesJson",
                table: "DocumentOcrFields",
                type: "nvarchar(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CanonicalKey",
                table: "DocumentOcrFields",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FieldStatus",
                table: "DocumentOcrFields",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NotesJson",
                table: "DocumentOcrFields",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reconciliation",
                table: "DocumentOcrFields",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "DocumentOcrFields",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DocumentOcrTexts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentOcrResultId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KycSessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyId = table.Column<byte[]>(type: "varbinary(8)", maxLength: 8, nullable: false),
                    MaskedNonce = table.Column<byte[]>(type: "varbinary(12)", maxLength: 12, nullable: false),
                    MaskedTag = table.Column<byte[]>(type: "varbinary(16)", maxLength: 16, nullable: false),
                    MaskedCiphertext = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    UnmaskedNonce = table.Column<byte[]>(type: "varbinary(12)", maxLength: 12, nullable: true),
                    UnmaskedTag = table.Column<byte[]>(type: "varbinary(16)", maxLength: 16, nullable: true),
                    UnmaskedCiphertext = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    UnmaskedPurgedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentOcrTexts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentOcrTexts_DocumentOcrResults_DocumentOcrResultId",
                        column: x => x.DocumentOcrResultId,
                        principalTable: "DocumentOcrResults",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrTexts_DocumentOcrResultId",
                table: "DocumentOcrTexts",
                column: "DocumentOcrResultId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentOcrTexts_KycSessionId",
                table: "DocumentOcrTexts",
                column: "KycSessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DocumentOcrTexts");

            migrationBuilder.DropColumn(
                name: "RawPurgeOnDecision",
                table: "KycSessions");

            migrationBuilder.DropColumn(
                name: "FieldNotesJson",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "RegistryVersion",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "CandidatesJson",
                table: "DocumentOcrFields");

            migrationBuilder.DropColumn(
                name: "CanonicalKey",
                table: "DocumentOcrFields");

            migrationBuilder.DropColumn(
                name: "FieldStatus",
                table: "DocumentOcrFields");

            migrationBuilder.DropColumn(
                name: "NotesJson",
                table: "DocumentOcrFields");

            migrationBuilder.DropColumn(
                name: "Reconciliation",
                table: "DocumentOcrFields");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "DocumentOcrFields");
        }
    }
}
