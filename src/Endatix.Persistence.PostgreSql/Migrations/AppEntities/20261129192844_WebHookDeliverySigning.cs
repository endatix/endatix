using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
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
                type: "text",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<Guid>(
                name: "WebHookVersion",
                table: "TenantSettings",
                type: "uuid",
                nullable: false,
                defaultValue: Guid.Empty);

            migrationBuilder.AddColumn<string>(
                name: "WebHookSigningJson",
                table: "Forms",
                type: "text",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<Guid>(
                name: "WebHookVersion",
                table: "Forms",
                type: "uuid",
                nullable: false,
                defaultValue: Guid.Empty);

            migrationBuilder.CreateTable(
                name: "WebHookAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    OwnerFormId = table.Column<long>(type: "bigint", nullable: true),
                    DestinationKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Generation = table.Column<Guid>(type: "uuid", nullable: false),
                    HookId = table.Column<long>(type: "bigint", nullable: false),
                    EventName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Started = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LatencyMs = table.Column<long>(type: "bigint", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StatusCode = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebHookAttempts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WebHookAttempts_TenantId_OwnerFormId_DestinationKey_Generat~",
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
