using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class AddDraftReceipts : Migration, IGuardedDowngrade
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DraftReceipts",
                columns: table => new
                {
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    FormId = table.Column<long>(type: "bigint", nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReviewedVersion = table.Column<long>(type: "bigint", nullable: false),
                    InputHash = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    CandidateHash = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    Response = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DraftReceipts", x => new { x.FormId, x.TenantId, x.UserId, x.Key });
                    table.ForeignKey(
                        name: "FK_DraftReceipts_Forms_FormId",
                        column: x => x.FormId,
                        principalTable: "Forms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        private const string ROLLBACK_CHECK = """
            IF EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId]='20261129170153_AddDraftReceipts')
                EXEC(N'IF EXISTS (SELECT 1 FROM [DraftReceipts] WITH (TABLOCKX,HOLDLOCK))
                    THROW 51000, ''Cannot remove accepted draft receipts.'', 1;');
            """;
        string IGuardedDowngrade.DowngradeCheck => ROLLBACK_CHECK;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ROLLBACK_CHECK);
            migrationBuilder.DropTable(
                name: "DraftReceipts");
        }
    }
}
