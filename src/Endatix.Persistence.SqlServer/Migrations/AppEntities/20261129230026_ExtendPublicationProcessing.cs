using Endatix.Framework.Scripts;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class ExtendPublicationProcessing : Migration, IGuardedPublicationMigration
    {

        string IGuardedPublicationMigration.UpgradeCheck => Sql("verify");
        string IGuardedPublicationMigration.ScriptStartCheck(string needsSource) => $$"""
            IF OBJECT_ID(N'__EFMigrationsHistory', N'U') IS NULL
                THROW 51000, 'Script requires the consolidated publication migration.', 1;
            IF {{needsSource}} AND NOT EXISTS
                (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129230026_ExtendPublicationProcessing')
                THROW 51000, 'Script requires the consolidated publication migration. Generate from an earlier retained migration.', 1;
            """;
        string IGuardedDowngrade.DowngradeCheck => Sql("rollback");

        private string Sql(string operation) => ScriptReader.ReadSqlScript($"Data/publication_processing_{operation}_v1.sql", GetType().Assembly);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DECLARE @row bigint; SELECT TOP (1) @row=[Id] FROM [FormPublications] WITH (TABLOCKX,HOLDLOCK);");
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
