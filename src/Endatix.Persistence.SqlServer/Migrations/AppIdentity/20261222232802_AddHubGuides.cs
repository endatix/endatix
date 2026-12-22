using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppIdentity
{
    /// <inheritdoc />
    public partial class AddHubGuides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HubGuides",
                schema: "identity",
                columns: table => new
                {
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    SeenEdition = table.Column<int>(type: "int", nullable: true),
                    ChecklistDismissed = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HubGuides", x => x.UserId);
                });

            // Everyone who can already sign in used the Hub before its first tour. No row means a new person, also
            // someone invited before this release who has not activated the account yet.
            migrationBuilder.Sql(
                """
                INSERT INTO [identity].[HubGuides] ([UserId], [SeenEdition], [ChecklistDismissed])
                SELECT [Id], 0, 1
                FROM [identity].[Users]
                WHERE [EmailConfirmed] = 1 OR LOWER([AuthProvider]) <> N'endatix';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HubGuides",
                schema: "identity");
        }
    }
}
