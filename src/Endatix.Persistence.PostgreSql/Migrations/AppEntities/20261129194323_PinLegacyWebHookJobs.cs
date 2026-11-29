using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppEntities
{
    /// <inheritdoc />
    public partial class PinLegacyWebHookJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SigningState",
                table: "WebHookAttempts",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "unknown");

            migrationBuilder.CreateTable(
                name: "LegacyWebHookJobBindings",
                columns: table => new
                {
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    JobId = table.Column<long>(type: "bigint", nullable: false),
                    OutboxMessageId = table.Column<long>(type: "bigint", nullable: false),
                    DestinationKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerFormId = table.Column<long>(type: "bigint", nullable: true),
                    Generation = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegacyWebHookJobBindings", x => new { x.TenantId, x.JobId });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LegacyWebHookJobBindings");

            migrationBuilder.DropColumn(
                name: "SigningState",
                table: "WebHookAttempts");
        }
    }
}
