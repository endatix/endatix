using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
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
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                EXEC(N'IF EXISTS (SELECT 1 FROM [DraftReceipts] WITH (TABLOCKX, HOLDLOCK) WHERE [ReviewedBaseline] IS NOT NULL)
                    THROW 51000, ''Cannot remove reviewed baseline evidence from accepted draft receipts.'', 1;');
                """);
            migrationBuilder.DropColumn(
                name: "ReviewedBaseline",
                table: "DraftReceipts");
        }
    }
}
