using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Modules.Integrations.Persistence.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class WebHookCutover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConvertedWebHookBinding",
                schema: "integrations",
                columns: table => new
                {
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    OutboxMessageId = table.Column<long>(type: "bigint", nullable: false),
                    EndpointId = table.Column<long>(type: "bigint", nullable: false),
                    OwnerFormId = table.Column<long>(type: "bigint", nullable: true),
                    DestinationKey = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    Generation = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConvertedWebHookBinding", x => new { x.TenantId, x.OutboxMessageId, x.EndpointId });
                    table.CheckConstraint("CK_ConvertedWebHookBinding_DestinationKey", "DATALENGTH(\"DestinationKey\") = 32");
                });

            migrationBuilder.CreateTable(
                name: "WebHookAuthority",
                schema: "integrations",
                columns: table => new
                {
                    Id = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebHookAuthority", x => x.Id);
                    table.CheckConstraint("CK_WebHookAuthority_Singleton", "\"Id\" = 1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConvertedWebHookBinding",
                schema: "integrations");

            migrationBuilder.DropTable(
                name: "WebHookAuthority",
                schema: "integrations");
        }
    }
}
