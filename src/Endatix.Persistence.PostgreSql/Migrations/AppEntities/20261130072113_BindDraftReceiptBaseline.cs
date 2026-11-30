using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class BindDraftReceiptBaseline : Migration, IGuardedDowngrade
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

        private const string ROLLBACK_CHECK = """
            DO $rollback$ BEGIN
                IF EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261130072113_BindDraftReceiptBaseline') THEN
                    LOCK TABLE "DraftReceipts" IN ACCESS EXCLUSIVE MODE;
                    IF EXISTS (SELECT FROM "DraftReceipts" WHERE "ReviewedBaseline" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Cannot remove reviewed baseline evidence from accepted draft receipts.';
                    END IF;
                END IF;
            END $rollback$;
            """;
        string IGuardedDowngrade.DowngradeCheck => ROLLBACK_CHECK;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ROLLBACK_CHECK);
            migrationBuilder.DropColumn(
                name: "ReviewedBaseline",
                table: "DraftReceipts");
        }
    }
}
