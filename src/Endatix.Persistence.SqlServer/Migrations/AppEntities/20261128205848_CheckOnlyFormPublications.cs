using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class CheckOnlyFormPublications : Migration
    {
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
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "FormPublications",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "publish");

            // Normal deploy scripts run this migration in one batch. Bind these names
            // after ADD COLUMN executes, while still in the migration transaction.
            migrationBuilder.Sql("""
                EXEC(N'ALTER TABLE [FormPublications] ADD CONSTRAINT [CK_FormPublications_CheckStage]
                    CHECK ([Mode] <> ''check'' OR [Status] IN (''queued'', ''checking'', ''checked'', ''refused'', ''failed''));
                CREATE INDEX [IX_FormPublications_CheckObservation] ON [FormPublications]
                    ([TenantId], [FormId], [DraftVersion], [BaselineToken], [CheckAttempt]) WHERE [Mode] = ''check'';
                CREATE UNIQUE INDEX [IX_FormPublications_Unfinished] ON [FormPublications]
                    ([TenantId], [FormId]) WHERE [CompletedAt] IS NULL AND [Mode] = ''publish'';');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM FormPublications WITH (TABLOCKX, HOLDLOCK) WHERE Mode = 'check')
                    THROW 51000, 'Cannot downgrade a database containing check operations.', 1;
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
