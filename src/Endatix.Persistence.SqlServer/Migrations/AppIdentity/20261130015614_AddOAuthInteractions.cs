using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppIdentity
{
    /// <inheritdoc />
    public partial class AddOAuthInteractions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OAuthInteractions",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Nonce = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Issuer = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Resource = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ClientName = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RenewalRequested = table.Column<bool>(type: "bit", nullable: false),
                    BrowserRequest = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CookieHash = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    DeviceHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    DeviceTokenId = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UserCode = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: true),
                    ResumeHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Decision = table.Column<string>(type: "nvarchar(5)", maxLength: 5, nullable: true),
                    RenewalApproved = table.Column<bool>(type: "bit", nullable: false),
                    AssertionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false),
                    SessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ContextId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LoginClient = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Completed = table.Column<bool>(type: "bit", nullable: false),
                    NextPoll = table.Column<DateTime>(type: "datetime2", nullable: false),
                    PollSeconds = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OAuthInteractions", x => x.Id);
                });

            migrationBuilder.UpdateData(
                schema: "identity",
                table: "OpenIddictApplications",
                keyColumn: "Id",
                keyValue: "endatix-cli",
                column: "Permissions",
                value: "[\"ept:authorization\",\"ept:device_authorization\",\"ept:token\",\"ept:revocation\",\"gt:authorization_code\",\"gt:urn:ietf:params:oauth:grant-type:device_code\",\"gt:refresh_token\",\"rst:code\"]");

            migrationBuilder.CreateIndex(
                name: "IX_OAuthInteractions_AssertionId",
                schema: "identity",
                table: "OAuthInteractions",
                column: "AssertionId",
                unique: true,
                filter: "[AssertionId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OAuthInteractions_DeviceHash",
                schema: "identity",
                table: "OAuthInteractions",
                column: "DeviceHash",
                unique: true,
                filter: "[DeviceHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OAuthInteractions_ExpiresAt",
                schema: "identity",
                table: "OAuthInteractions",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_OAuthInteractions_ResumeHash",
                schema: "identity",
                table: "OAuthInteractions",
                column: "ResumeHash",
                unique: true,
                filter: "[ResumeHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OAuthInteractions_UserCode",
                schema: "identity",
                table: "OAuthInteractions",
                column: "UserCode",
                unique: true,
                filter: "[UserCode] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OAuthInteractions",
                schema: "identity");

            migrationBuilder.UpdateData(
                schema: "identity",
                table: "OpenIddictApplications",
                keyColumn: "Id",
                keyValue: "endatix-cli",
                column: "Permissions",
                value: "[\"ept:authorization\",\"ept:token\",\"ept:revocation\",\"gt:authorization_code\",\"gt:refresh_token\",\"rst:code\"]");
        }
    }
}
