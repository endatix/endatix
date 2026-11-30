using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Persistence.SqlServer.Migrations.AppIdentity;

/// <inheritdoc />
public partial class SeedApiAccess : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        INSERT INTO [identity].[Permissions]
            ([Id], [Name], [Description], [Category], [IsSystemDefined], [IsActive], [CreatedAt], [IsDeleted])
        VALUES (1439907347219611991, 'access.apps.api', 'Use delegated product API operations', 'access', 1, 1, GETUTCDATE(), 0);

        INSERT INTO [identity].[RolePermissions]
            ([Id], [RoleId], [PermissionId], [GrantedAt], [IsActive], [CreatedAt], [IsDeleted])
        SELECT 1439907347219611992, [Id], 1439907347219611991, GETUTCDATE(), 1, GETUTCDATE(), 0
        FROM [identity].[Roles]
        WHERE [Id] = 1439907347219611688 AND [TenantId] = 0 AND [IsSystemDefined] = 1 AND [NormalizedName] = 'CREATOR';
        UPDATE [identity].[AccessVersions] SET [Value] = NEWID() WHERE [TenantId] IN (-1, 0);
        """);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DELETE FROM [identity].[RolePermissions] WHERE [PermissionId] = 1439907347219611991;
        DELETE FROM [identity].[Permissions] WHERE [Id] = 1439907347219611991 AND [Name] = 'access.apps.api';
        UPDATE [identity].[AccessVersions] SET [Value] = NEWID() WHERE [TenantId] IN (-1, 0);
        """);
}
