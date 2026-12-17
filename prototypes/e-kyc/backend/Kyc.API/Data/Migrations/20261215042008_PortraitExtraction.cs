using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kyc.API.Data.Migrations
{
    /// <inheritdoc />
    public partial class PortraitExtraction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConfigurationVersion",
                table: "DocumentPortraits",
                type: "nvarchar(48)",
                maxLength: 48,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CorrelationId",
                table: "DocumentPortraits",
                type: "nvarchar(96)",
                maxLength: 96,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PageEvidenceRefs",
                table: "DocumentPortraits",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "QualityCodes",
                table: "DocumentPortraits",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Region",
                table: "DocumentPortraits",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InputsJson",
                table: "AssessmentRecords",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConfigurationVersion",
                table: "DocumentPortraits");

            migrationBuilder.DropColumn(
                name: "CorrelationId",
                table: "DocumentPortraits");

            migrationBuilder.DropColumn(
                name: "PageEvidenceRefs",
                table: "DocumentPortraits");

            migrationBuilder.DropColumn(
                name: "QualityCodes",
                table: "DocumentPortraits");

            migrationBuilder.DropColumn(
                name: "Region",
                table: "DocumentPortraits");

            migrationBuilder.DropColumn(
                name: "InputsJson",
                table: "AssessmentRecords");
        }
    }
}
