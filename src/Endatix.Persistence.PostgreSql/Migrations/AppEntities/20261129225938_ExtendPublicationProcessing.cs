using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class ExtendPublicationProcessing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_Dispatch",
                table: "FormPublications",
                column: "Id",
                filter: "\"CompletedAt\" IS NULL");

            migrationBuilder.AddColumn<string>(
                name: "FailureIntent",
                table: "FormPublications",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StageClaimUntil",
                table: "FormPublications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcknowledgedFindingProofsJson",
                table: "FormPublications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CheckedConsentVersion",
                table: "FormPublications",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AcknowledgedFindingProofsJson",
                table: "FormPublications");

            migrationBuilder.DropColumn(
                name: "CheckedConsentVersion",
                table: "FormPublications");

            migrationBuilder.DropColumn(
                name: "FailureIntent",
                table: "FormPublications");

            migrationBuilder.DropColumn(
                name: "StageClaimUntil",
                table: "FormPublications");

            migrationBuilder.DropIndex(
                name: "IX_FormPublications_Dispatch",
                table: "FormPublications");
        }
    }
}
