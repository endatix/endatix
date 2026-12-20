using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Persistence.SqlServer.Migrations.AppIdentity;

/// <summary>Seed publication grants for existing editor roles once during expansion.</summary>
public partial class SeedFormPublishPermission : Migration
{
    /// <inheritdoc/>
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF EXISTS (SELECT 1 FROM [identity].[Permissions] WHERE [Name] = N'forms.publish' AND ([IsActive] = 0 OR [IsDeleted] = 1))
                THROW 51000, 'Resolve the inactive or deleted forms.publish catalog entry before upgrading.', 1;

            INSERT INTO [identity].[Permissions]
                ([Id], [Name], [Description], [Category], [IsSystemDefined], [IsActive], [CreatedAt], [IsDeleted])
            SELECT 1439907347219611840, N'forms.publish', N'Permission: forms.publish', N'forms', 1, 1, SYSUTCDATETIME(), 0
            WHERE NOT EXISTS (SELECT 1 FROM [identity].[Permissions] WHERE [Name] = N'forms.publish');

            -- Role and grant IDs issued by the app are positive. A negative role ID identifies only the seeded grant.
            INSERT INTO [identity].[RolePermissions]
                ([Id], [RoleId], [PermissionId], [GrantedAt], [ExpiresAt], [IsActive], [CreatedAt], [IsDeleted])
            SELECT -r.[Id], r.[Id], publish.[Id], SYSUTCDATETIME(),
                   CASE WHEN COUNT_BIG(*) = COUNT_BIG(g.[ExpiresAt]) THEN MAX(g.[ExpiresAt]) END, 1, SYSUTCDATETIME(), 0
            FROM [identity].[RolePermissions] g
            JOIN [identity].[Roles] r ON r.[Id] = g.[RoleId] AND r.[IsActive] = 1
            JOIN [identity].[Permissions] edit ON edit.[Id] = g.[PermissionId] AND edit.[Name] = N'forms.edit'
            JOIN [identity].[Permissions] publish ON publish.[Name] = N'forms.publish'
            WHERE g.[IsActive] = 1 AND g.[IsDeleted] = 0 AND edit.[IsActive] = 1 AND edit.[IsDeleted] = 0
              AND publish.[IsActive] = 1 AND publish.[IsDeleted] = 0
              AND (g.[ExpiresAt] IS NULL OR g.[ExpiresAt] > SYSUTCDATETIME())
              AND NOT EXISTS (SELECT 1 FROM [identity].[RolePermissions] prior
                              WHERE prior.[RoleId] = r.[Id] AND prior.[PermissionId] = publish.[Id])
            GROUP BY r.[Id], publish.[Id];

            UPDATE [identity].[AccessVersions] SET [Value] = NEWID() WHERE [TenantId] = 0;
            """);
    }

    /// <inheritdoc/>
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Roll back the application without downgrading the database. Replaying the publication grant migration could restore revoked grants.");
}
