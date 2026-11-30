using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Modules.Integrations.Persistence.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class WebHookEndpoints : Migration
    {
        private static readonly string[] _scopeColumns = ["TenantId", "FormId"];
        private static readonly string[] _clientColumns = ["TenantId", "OwnerClientId"];
        private static readonly string[] _subscriptionKey = ["TenantId", "OwnerClientId", "UrlDigest"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "integrations");

            migrationBuilder.CreateTable(
                name: "WebHookEndpoints",
                schema: "integrations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    FormId = table.Column<long>(type: "bigint", nullable: true),
                    Url = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    EventTypesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CustomHeadersCiphertext = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LegacyGeneration = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Source = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    OwnerClientId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true, collation: "Latin1_General_100_BIN2"),
                    UrlDigest = table.Column<byte[]>(type: "binary(32)", nullable: true),
                    IsEnabled = table.Column<bool>(type: "bit", nullable: false),
                    DisabledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DisabledReason = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    FirstFailureAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CreatedByUserId = table.Column<long>(type: "bigint", nullable: true),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    SigningSecretCiphertext = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SigningSecretHint = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PreviousSigningSecretCiphertext = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    PreviousSecretExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebHookEndpoints", x => x.Id);
                    table.CheckConstraint("CK_WebHookEndpoints_OwnedDigest", "(\"OwnerClientId\" IS NULL AND \"UrlDigest\" IS NULL) OR\n(\"OwnerClientId\" IS NOT NULL AND \"UrlDigest\" IS NOT NULL AND DATALENGTH(\"UrlDigest\") = 32)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_WebHookEndpoints_TenantId_FormId",
                schema: "integrations",
                table: "WebHookEndpoints",
                columns: _scopeColumns,
                filter: "\"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WebHookEndpoints_TenantId_OwnerClientId",
                schema: "integrations",
                table: "WebHookEndpoints",
                columns: _clientColumns,
                filter: "\"OwnerClientId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WebHookEndpoints_TenantId_OwnerClientId_UrlDigest",
                schema: "integrations",
                table: "WebHookEndpoints",
                columns: _subscriptionKey,
                unique: true,
                filter: "\"OwnerClientId\" IS NOT NULL AND \"DeletedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WebHookEndpoints",
                schema: "integrations");
        }
    }
}
