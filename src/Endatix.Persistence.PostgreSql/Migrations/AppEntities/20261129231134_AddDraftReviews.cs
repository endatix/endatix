using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class AddDraftReviews : Migration
    {
        private static readonly string[] _ownerKey = ["TenantId", "FormId", "UserId", "OperationKey"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DraftReviewMode",
                table: "TenantSettings",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DraftReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    FormId = table.Column<long>(type: "bigint", nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    OperationKey = table.Column<Guid>(type: "uuid", nullable: false),
                    Request = table.Column<string>(type: "text", nullable: false),
                    Edit = table.Column<string>(type: "text", nullable: false),
                    CommitKey = table.Column<Guid>(type: "uuid", nullable: false),
                    Binding = table.Column<string>(type: "character varying(43)", unicode: false, maxLength: 43, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Receipt = table.Column<string>(type: "text", nullable: true),
                    RedeemedAssertionId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DraftReviews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DraftReviews_Forms_FormId",
                        column: x => x.FormId,
                        principalTable: "Forms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DraftReviews_CommitKey",
                table: "DraftReviews",
                column: "CommitKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DraftReviews_FormId",
                table: "DraftReviews",
                column: "FormId");

            migrationBuilder.CreateIndex(
                name: "IX_DraftReviews_RedeemedAssertionId",
                table: "DraftReviews",
                column: "RedeemedAssertionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DraftReviews_TenantId_FormId_UserId_OperationKey",
                table: "DraftReviews",
                columns: _ownerKey,
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DraftReviews");

            migrationBuilder.DropColumn(
                name: "DraftReviewMode",
                table: "TenantSettings");
        }
    }
}
