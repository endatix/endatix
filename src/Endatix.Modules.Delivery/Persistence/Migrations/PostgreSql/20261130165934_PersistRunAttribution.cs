using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Modules.Delivery.Persistence.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class PersistRunAttribution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "CurrentRunResendUserId",
                schema: "delivery",
                table: "Deliveries",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CurrentRunResendUserId",
                schema: "delivery",
                table: "Deliveries");
        }
    }
}
