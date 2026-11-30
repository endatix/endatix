using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.SqlServer.Migrations.AppIdentity
{
    /// <inheritdoc />
    public partial class RegisterReviewedCliScopes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ApprovedScopeText",
                schema: "identity",
                table: "OAuthInteractions",
                type: "nvarchar(104)",
                maxLength: 104,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestedScopeText",
                schema: "identity",
                table: "OAuthInteractions",
                type: "nvarchar(104)",
                maxLength: 104,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OAuthReviewedSessionGrants",
                schema: "identity",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ApprovedScopeText = table.Column<string>(type: "nvarchar(104)", maxLength: 104, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OAuthReviewedSessionGrants", x => x.SessionId);
                    table.ForeignKey(
                        name: "FK_OAuthReviewedSessionGrants_LoginSessions_SessionId",
                        column: x => x.SessionId,
                        principalSchema: "identity",
                        principalTable: "LoginSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql($$"""
                DECLARE @p nvarchar(max), @products nvarchar(max) = N'{{PRODUCTS}}';
                SELECT @p = [Permissions] FROM [identity].[OpenIddictApplications] WITH (UPDLOCK,HOLDLOCK)
                  WHERE [Id] = 'endatix-cli' AND [ClientId] = 'endatix-cli' AND [ClientType] = 'public' AND [ApplicationType] = 'native';
                IF @p IS NULL OR ISJSON(@p) <> 1 OR LEFT(LTRIM(@p),1) <> '['
                    THROW 51000, 'Unexpected CLI registration; reconcile scope permissions before migrating.', 1;
                IF EXISTS (SELECT 1 FROM OPENJSON(@p) WHERE [type] <> 1)
                    OR EXISTS (SELECT 1 FROM OPENJSON(@p) p JOIN OPENJSON(@products) s ON p.value COLLATE Latin1_General_100_BIN2 = s.value)
                    THROW 51000, 'Unexpected CLI registration; reconcile scope permissions before migrating.', 1;
                DECLARE @i int = 0;
                WHILE @i < 6
                BEGIN
                    SELECT @p = JSON_MODIFY(@p, 'append $', value) FROM OPENJSON(@products) WHERE CONVERT(int,[key]) = @i;
                    SET @i += 1;
                END;
                UPDATE [identity].[OpenIddictApplications] SET [Permissions] = @p WHERE [Id] = 'endatix-cli';
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_OAuthInteractions_ScopeDecision",
                schema: "identity",
                table: "OAuthInteractions",
                sql: "(\"RequestedScopeText\" IS NULL AND \"ApprovedScopeText\" IS NULL) OR\n(\"RequestedScopeText\" IS NOT NULL AND ((\"Decision\" IS NULL AND \"ApprovedScopeText\" IS NULL) OR\n(\"Decision\" IS NOT NULL AND \"ApprovedScopeText\" IS NOT NULL)))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($$"""
                IF EXISTS (SELECT 1 FROM [identity].[OAuthInteractions] WHERE [RequestedScopeText] IS NOT NULL AND [ExpiresAt] > SYSUTCDATETIME())
                    OR EXISTS (SELECT 1 FROM [identity].[OAuthReviewedSessionGrants] g JOIN [identity].[LoginSessions] l ON l.[Id] = g.[SessionId] WHERE l.[RevokedAt] IS NULL AND l.[ExpiresAt] > SYSUTCDATETIME())
                    THROW 51000, 'Expire pending product requests and revoke product-aware sessions before downgrade.', 1;
                UPDATE a SET [Permissions] = (
                    SELECT CONCAT('[', STRING_AGG(CONVERT(nvarchar(max), CONCAT('"',STRING_ESCAPE(p.value,'json'),'"')), ',')
                        WITHIN GROUP (ORDER BY CONVERT(int,p.[key])), ']')
                    FROM OPENJSON(a.[Permissions]) p WHERE NOT EXISTS (
                        SELECT 1 FROM OPENJSON(N'{{PRODUCTS}}') s WHERE p.value COLLATE Latin1_General_100_BIN2 = s.value))
                  FROM [identity].[OpenIddictApplications] a WHERE a.[Id] = 'endatix-cli' AND a.[ClientId] = 'endatix-cli';
                """);

            migrationBuilder.DropTable(
                name: "OAuthReviewedSessionGrants",
                schema: "identity");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OAuthInteractions_ScopeDecision",
                schema: "identity",
                table: "OAuthInteractions");

            migrationBuilder.DropColumn(
                name: "ApprovedScopeText",
                schema: "identity",
                table: "OAuthInteractions");

            migrationBuilder.DropColumn(
                name: "RequestedScopeText",
                schema: "identity",
                table: "OAuthInteractions");


        }
        private const string PRODUCTS = """["scp:forms:read","scp:submissions:read","scp:submissions:write","scp:webhooks:read","scp:webhooks:test","scp:webhooks:manage"]""";
    }
}
