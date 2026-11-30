using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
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
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);
        }

        private const string ROLLBACK_CHECK = """
            IF EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261130072113_BindDraftReceiptBaseline')
                EXEC(N'IF EXISTS (SELECT 1 FROM [DraftReceipts] WITH (TABLOCKX,HOLDLOCK) WHERE [ReviewedBaseline] IS NOT NULL)
                    THROW 51000, ''Cannot remove reviewed baseline evidence from accepted draft receipts.'', 1;');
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
