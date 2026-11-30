using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class BindDraftReceiptBaseline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReviewedBaseline",
                table: "DraftReceipts",
                type: "character varying(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "DraftReceipts" IN ACCESS EXCLUSIVE MODE;
                DO $rollback$ BEGIN
                    IF EXISTS (SELECT 1 FROM "DraftReceipts" WHERE "ReviewedBaseline" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot remove reviewed baseline evidence from accepted draft receipts.';
                    END IF;
                END $rollback$;
                """);
            migrationBuilder.DropColumn(
                name: "ReviewedBaseline",
                table: "DraftReceipts");
        }
    }
}
