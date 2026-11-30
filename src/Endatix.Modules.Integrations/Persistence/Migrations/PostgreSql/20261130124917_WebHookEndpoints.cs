using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Modules.Integrations.Persistence.Migrations.PostgreSql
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
                    Url = table.Column<string>(type: "text", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: true),
                    EventTypesJson = table.Column<string>(type: "text", nullable: false),
                    CustomHeadersCiphertext = table.Column<string>(type: "text", nullable: true),
                    LegacyGeneration = table.Column<Guid>(type: "uuid", nullable: true),
                    Source = table.Column<string>(type: "text", nullable: false),
                    OwnerClientId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true, collation: "C"),
                    UrlDigest = table.Column<byte[]>(type: "bytea", nullable: true),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    DisabledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DisabledReason = table.Column<string>(type: "text", nullable: true),
                    FirstFailureAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByUserId = table.Column<long>(type: "bigint", nullable: true),
                    ModifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    SigningSecretCiphertext = table.Column<string>(type: "text", nullable: false),
                    SigningSecretHint = table.Column<string>(type: "text", nullable: false),
                    PreviousSigningSecretCiphertext = table.Column<string>(type: "text", nullable: true),
                    PreviousSecretExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebHookEndpoints", x => x.Id);
                    table.CheckConstraint("CK_WebHookEndpoints_OwnedDigest", "(\"OwnerClientId\" IS NULL AND \"UrlDigest\" IS NULL) OR\n(\"OwnerClientId\" IS NOT NULL AND \"UrlDigest\" IS NOT NULL AND octet_length(\"UrlDigest\") = 32)");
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
