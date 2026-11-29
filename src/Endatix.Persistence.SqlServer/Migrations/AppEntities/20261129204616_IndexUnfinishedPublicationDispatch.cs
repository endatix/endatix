using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class IndexUnfinishedPublicationDispatch : Migration
    {
        private static readonly string[] _included = ["CompletedAt", "IsDeleted", "TenantId", "FormId", "Status"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FormPublications_Dispatch",
                table: "FormPublications",
                column: "Id",
                filter: "\"CompletedAt\" IS NULL")
                .Annotation("SqlServer:Include", _included);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormPublications_Dispatch",
                table: "FormPublications");
        }
    }
}
