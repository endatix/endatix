using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class WebHookDeliverySigning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WebHookSigningJson",
                table: "TenantSettings",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<Guid>(
                name: "WebHookVersion",
                table: "TenantSettings",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: Guid.Empty);

            migrationBuilder.AddColumn<string>(
                name: "WebHookSigningJson",
                table: "Forms",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<Guid>(
                name: "WebHookVersion",
                table: "Forms",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: Guid.Empty);

            migrationBuilder.CreateTable(
                name: "WebHookAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    OwnerFormId = table.Column<long>(type: "bigint", nullable: true),
                    DestinationKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Generation = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    HookId = table.Column<long>(type: "bigint", nullable: false),
                    EventName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Started = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    LatencyMs = table.Column<long>(type: "bigint", nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    StatusCode = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebHookAttempts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WebHookAttempts_TenantId_OwnerFormId_DestinationKey_Generation_Id",
                table: "WebHookAttempts",
                columns: new[] { "TenantId", "OwnerFormId", "DestinationKey", "Generation", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WebHookAttempts");

            migrationBuilder.DropColumn(
                name: "WebHookSigningJson",
                table: "TenantSettings");

            migrationBuilder.DropColumn(
                name: "WebHookVersion",
                table: "TenantSettings");

            migrationBuilder.DropColumn(
                name: "WebHookSigningJson",
                table: "Forms");

            migrationBuilder.DropColumn(
                name: "WebHookVersion",
                table: "Forms");
        }
    }
}
