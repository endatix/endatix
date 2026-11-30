using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class CheckOnlyFormPublications : Migration
    {
        private static readonly string[] _observation = ["TenantId", "FormId", "DraftVersion", "BaselineToken", "CheckAttempt"];
        private static readonly string[] _form = ["TenantId", "FormId"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormPublications_Unfinished",
                table: "FormPublications");

            migrationBuilder.AddColumn<long>("CheckAttempt", "FormPublications", type: "bigint", nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaselineToken",
                table: "FormPublications",
                type: "character varying(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "FormPublications",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "publish");

            migrationBuilder.AddCheckConstraint("CK_FormPublications_CheckStage", "FormPublications",
                "\"Mode\" <> 'check' OR \"Status\" IN ('queued','checking','checked','refused','failed')");

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_CheckObservation",
                table: "FormPublications",
                columns: _observation,
                filter: "\"Mode\" = 'check'");

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_Unfinished",
                table: "FormPublications",
                columns: _form,
                unique: true,
                filter: "\"CompletedAt\" IS NULL AND \"Mode\" = 'publish'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "FormPublications" IN ACCESS EXCLUSIVE MODE;
                DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM "FormPublications" WHERE "Mode" = 'check') THEN
                    RAISE EXCEPTION 'Cannot downgrade a database containing check operations.';
                END IF;
                END $$;
                """);
            migrationBuilder.DropCheckConstraint("CK_FormPublications_CheckStage", "FormPublications");
            migrationBuilder.DropIndex(
                name: "IX_FormPublications_CheckObservation",
                table: "FormPublications");

            migrationBuilder.DropIndex(
                name: "IX_FormPublications_Unfinished",
                table: "FormPublications");

            migrationBuilder.DropColumn("CheckAttempt", "FormPublications");

            migrationBuilder.DropColumn(
                name: "BaselineToken",
                table: "FormPublications");

            migrationBuilder.DropColumn(
                name: "Mode",
                table: "FormPublications");

            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_Unfinished",
                table: "FormPublications",
                columns: _form,
                unique: true,
                filter: "\"CompletedAt\" IS NULL");
        }
    }
}
