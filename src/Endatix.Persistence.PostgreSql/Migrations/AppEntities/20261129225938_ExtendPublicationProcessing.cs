using Endatix.Framework.Scripts;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class ExtendPublicationProcessing : Migration, IGuardedPublicationMigration
    {
        string IGuardedPublicationMigration.UpgradeCheck => Sql("verify");
        string IGuardedPublicationMigration.ScriptStartCheck(string needsSource) => $$"""
            DO $start$ BEGIN
                IF to_regclass('"__EFMigrationsHistory"') IS NULL THEN RAISE EXCEPTION 'Script requires the consolidated publication migration.'; END IF;
                IF {{needsSource}} AND NOT EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE "MigrationId"='20261129225938_ExtendPublicationProcessing') THEN
                    RAISE EXCEPTION 'Script requires the consolidated publication migration. Generate from an earlier retained migration.';
                END IF;
            END $start$;
            """;
        string IGuardedDowngrade.DowngradeCheck => Sql("rollback");

        private string Sql(string operation) => ScriptReader.ReadSqlScript($"Data/publication_processing_{operation}_v1.sql", GetType().Assembly);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("LOCK TABLE \"FormPublications\" IN ACCESS EXCLUSIVE MODE;");
            migrationBuilder.Sql(Sql("verify"));
            migrationBuilder.Sql(Sql("extend"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Sql("rollback"));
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
