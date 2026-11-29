using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Persistence.PostgreSql.Migrations.AppIdentity;

/// <summary>Seed publication grants for existing editor roles once during expansion.</summary>
public partial class SeedFormPublishPermission : Migration
{
    /// <inheritdoc/>
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $seed$
            BEGIN
                IF EXISTS (SELECT 1 FROM identity."Permissions" WHERE "Name" = 'forms.publish' AND (NOT "IsActive" OR "IsDeleted")) THEN
                    RAISE EXCEPTION 'Resolve the inactive or deleted forms.publish catalog entry before upgrading.';
                END IF;
            END $seed$;

            INSERT INTO identity."Permissions"
                ("Id", "Name", "Description", "Category", "IsSystemDefined", "IsActive", "CreatedAt", "IsDeleted")
            SELECT 1439907347219611840, 'forms.publish', 'Permission: forms.publish', 'forms', TRUE, TRUE, NOW(), FALSE
            WHERE NOT EXISTS (SELECT 1 FROM identity."Permissions" WHERE "Name" = 'forms.publish');

            -- Role and grant IDs issued by the app are positive. A negative role ID identifies only the seeded grant.
            INSERT INTO identity."RolePermissions"
                ("Id", "RoleId", "PermissionId", "GrantedAt", "ExpiresAt", "IsActive", "CreatedAt", "IsDeleted")
            SELECT -r."Id", r."Id", publish."Id", NOW(),
                   CASE WHEN COUNT(*) = COUNT(g."ExpiresAt") THEN MAX(g."ExpiresAt") END, TRUE, NOW(), FALSE
            FROM identity."RolePermissions" g
            JOIN identity."Roles" r ON r."Id" = g."RoleId" AND r."IsActive"
            JOIN identity."Permissions" edit ON edit."Id" = g."PermissionId" AND edit."Name" = 'forms.edit'
            JOIN identity."Permissions" publish ON publish."Name" = 'forms.publish'
            WHERE g."IsActive" AND NOT g."IsDeleted" AND edit."IsActive" AND NOT edit."IsDeleted"
              AND publish."IsActive" AND NOT publish."IsDeleted"
              AND (g."ExpiresAt" IS NULL OR g."ExpiresAt" > NOW())
              AND NOT EXISTS (SELECT 1 FROM identity."RolePermissions" prior
                              WHERE prior."RoleId" = r."Id" AND prior."PermissionId" = publish."Id")
            GROUP BY r."Id", publish."Id";

            UPDATE identity."AccessVersions" SET "Value" = gen_random_uuid() WHERE "TenantId" = 0;
            """);
    }

    /// <inheritdoc/>
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Roll back the application without downgrading the database. Replaying the publication grant migration could restore revoked grants.");
}
