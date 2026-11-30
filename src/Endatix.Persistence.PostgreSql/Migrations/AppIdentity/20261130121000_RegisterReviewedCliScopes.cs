using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Endatix.Persistence.PostgreSql.Migrations.AppIdentity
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
                type: "character varying(104)",
                maxLength: 104,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestedScopeText",
                schema: "identity",
                table: "OAuthInteractions",
                type: "character varying(104)",
                maxLength: 104,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OAuthReviewedSessionGrants",
                schema: "identity",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApprovedScopeText = table.Column<string>(type: "character varying(104)", maxLength: 104, nullable: false)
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
                DO $migration$
                DECLARE current_permissions jsonb;
                BEGIN
                    SELECT "Permissions"::jsonb INTO STRICT current_permissions FROM identity."OpenIddictApplications"
                      WHERE "Id" = 'endatix-cli' AND "ClientId" = 'endatix-cli' AND "ClientType" = 'public'
                        AND "ApplicationType" = 'native' FOR UPDATE;
                    IF current_permissions IS NULL OR jsonb_typeof(current_permissions) <> 'array'
                        OR EXISTS (SELECT 1 FROM jsonb_array_elements(current_permissions) p WHERE jsonb_typeof(p) <> 'string')
                        OR EXISTS (SELECT 1 FROM jsonb_array_elements_text('{{PRODUCTS}}'::jsonb) p WHERE current_permissions ? p)
                    THEN RAISE EXCEPTION 'Unexpected CLI registration; reconcile scope permissions before migrating.';
                    END IF;
                    UPDATE identity."OpenIddictApplications" SET "Permissions" = (current_permissions || '{{PRODUCTS}}'::jsonb)::text
                      WHERE "Id" = 'endatix-cli';
                END; $migration$;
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
                DO $migration$ BEGIN
                    IF EXISTS (SELECT 1 FROM identity."OAuthInteractions" WHERE "RequestedScopeText" IS NOT NULL AND "ExpiresAt" > now())
                      OR EXISTS (SELECT 1 FROM identity."OAuthReviewedSessionGrants" g JOIN identity."LoginSessions" l ON l."Id" = g."SessionId" WHERE l."RevokedAt" IS NULL AND l."ExpiresAt" > now())
                    THEN RAISE EXCEPTION 'Expire pending product requests and revoke product-aware sessions before downgrade.';
                    END IF;
                END; $migration$;
                UPDATE identity."OpenIddictApplications" a SET "Permissions" = (
                    SELECT coalesce(jsonb_agg(p.value ORDER BY p.ordinality),'[]'::jsonb)::text
                    FROM jsonb_array_elements(a."Permissions"::jsonb) WITH ORDINALITY p(value, ordinality)
                    WHERE NOT ('{{PRODUCTS}}'::jsonb @> jsonb_build_array(p.value)))
                  WHERE a."Id" = 'endatix-cli' AND a."ClientId" = 'endatix-cli';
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
