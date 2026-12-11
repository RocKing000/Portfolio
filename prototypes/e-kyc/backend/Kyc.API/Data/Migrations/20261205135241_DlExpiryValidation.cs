using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class DlExpiryValidation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExpiryCode",
                table: "DocumentOcrResults",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpiryDate",
                table: "DocumentOcrResults",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExpiryDecidedAt",
                table: "DocumentOcrResults",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExpiryDecidedBy",
                table: "DocumentOcrResults",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ExpiryEvaluatedOn",
                table: "DocumentOcrResults",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExpiryStatus",
                table: "DocumentOcrResults",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExpiryTimeZone",
                table: "DocumentOcrResults",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RejectReasonsJson",
                table: "DocumentOcrResults",
                type: "nvarchar(1024)",
                maxLength: 1024,
                nullable: true);

            // Rule R1. Driving licence results analysed before this migration have no expiry decision: they are marked
            // UNRESOLVED so that they can never pass or be approved without a reviewer reading the date. Nothing else
            // (and no audit history) is changed. EXEC keeps the idempotent script valid (columns bound at run time).
            migrationBuilder.Sql(@"EXEC(N'UPDATE [DocumentOcrResults] SET [ExpiryStatus] = ''UNRESOLVED'', [ExpiryCode] = ''EXPIRY_NOT_EVALUATED'',
    [ExpiryDecidedBy] = ''migration:R1'', [ExpiryDecidedAt] = SYSDATETIMEOFFSET()
WHERE [DocumentType] = ''DRIVING_LICENSE'' AND [ExpiryStatus] IS NULL;');");

            // An established EXPIRED status is final: the database rejects any change of it (or of its date).
            migrationBuilder.Sql(@"EXEC(N'CREATE TRIGGER [TR_DocumentOcrResults_ExpiredIsFinal] ON [DocumentOcrResults] AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM deleted d JOIN inserted i ON i.[Id] = d.[Id]
               WHERE d.[ExpiryStatus] = ''EXPIRED''
                 AND (i.[ExpiryStatus] IS NULL OR i.[ExpiryStatus] <> ''EXPIRED''
                      OR ISNULL(i.[ExpiryDate], ''00010101'') <> ISNULL(d.[ExpiryDate], ''00010101'')))
        THROW 51003, ''An EXPIRED document status is final and cannot be changed.'', 1;
END');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS [TR_DocumentOcrResults_ExpiredIsFinal];");

            migrationBuilder.DropColumn(
                name: "ExpiryCode",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "ExpiryDate",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "ExpiryDecidedAt",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "ExpiryDecidedBy",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "ExpiryEvaluatedOn",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "ExpiryStatus",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "ExpiryTimeZone",
                table: "DocumentOcrResults");

            migrationBuilder.DropColumn(
                name: "RejectReasonsJson",
                table: "DocumentOcrResults");
        }
    }
}
