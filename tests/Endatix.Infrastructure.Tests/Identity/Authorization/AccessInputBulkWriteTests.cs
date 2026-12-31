using System.Text.RegularExpressions;
using Endatix.Core.Entities.Identity;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity.Authorization;

/// <summary>
/// A bulk <c>ExecuteUpdate</c> / <c>ExecuteDelete</c> or raw SQL bypasses the change tracker, so it changes an access
/// input without changing the access version. No code in <c>src/</c> may run one over an access input. The scan reads
/// statements, so a bulk write over a query held in a variable is out of its reach. An <c>ExecuteUpdate</c> on users
/// that sets only <see cref="_userColumnsOutsideAccess"/> is allowed, and so is one run through
/// <c>AppIdentityDbContext.UpdateUserMovingAccessVersionAsync</c>, which moves the user's access versions with it.
/// </summary>
public sealed partial class AccessInputBulkWriteTests
{
    [Fact]
    public void Model_DeclaresTheAccessInputs()
    {
        // Arrange
        using var db = CreateContext();

        // Act
        var inputs = AccessInputs(db).Select(entityType => entityType.ClrType);

        // Assert
        inputs.Should().BeEquivalentTo(
            [typeof(AppRole), typeof(AppUser), typeof(Permission), typeof(RolePermission), typeof(IdentityUserRole<long>)]);
    }

    [Fact]
    public void Source_RunsNoBulkWriteOverAnAccessInput()
    {
        // Arrange
        var patterns = AccessInputPatterns();
        var srcRoot = Path.Combine(RepositoryRoot(), "src");

        // Act
        var offenders = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsGenerated(path))
            .SelectMany(path => FindBulkWrites(File.ReadAllText(path), patterns)
                .Select(statement => $"{Path.GetRelativePath(srcRoot, path)}: {statement}"))
            .ToList();

        // Assert
        offenders.Should().BeEmpty(
            "a bulk write over an access input skips the access version; load the rows and save them through the context instead");
    }

    [Theory]
    [InlineData("await db.Roles.Where(r => r.Id == id).ExecuteDeleteAsync(ct);")]
    [InlineData("identityDbContext.UserRoles.Where(x => x.UserId == 1).ExecuteDelete();")]
    [InlineData("await db.RolePermissions.Where(x => x.IsActive).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);")]
    [InlineData("db.Set<AppUser>().Where(u => u.TenantId == 1).ExecuteUpdate(s => s.SetProperty(u => u.TenantId, 0));")]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"DELETE FROM identity.\\\"UserRoles\\\" WHERE 1 = 1\", ct);")]
    public void FindBulkWrites_BulkWriteOverAnAccessInput_IsReported(string code)
    {
        // Arrange
        var patterns = AccessInputPatterns();

        // Act
        var found = FindBulkWrites(code, patterns);

        // Assert
        found.Should().ContainSingle();
    }

    [Theory]
    [InlineData("await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TenantId, 0).SetProperty(u => u.AccessFailedCount, 0), ct);")]
    [InlineData("await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, \"x\"), ct);")]
    [InlineData("await db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(ct);")]
    [InlineData("await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.AccessFailedCount, 0).SetProperty(u => ((AppUser)u).TenantId, 0), ct);")]
    [InlineData("await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastLoginAt, now).SetProperty(u => u.UserName, \"x\"), ct);")]
    [InlineData("await db.Users.Join(db.UserRoles, u => u.Id, r => r.UserId, (u, r) => u).ExecuteUpdateAsync(s => s.SetProperty(u => u.AccessFailedCount, 0), ct);")]
    [InlineData("await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.RefreshTokenHash, (string?)null).SetProperty(u => u.SecurityStamp, stamp), ct);")]
    [InlineData("await db.UpdateUserMovingAccessVersionAsync(id, async token => await db.Users.Where(user => user.Id == id).ExecuteUpdateAsync(set => set.SetProperty(user => user.SecurityStamp, stamp), token) + await db.Users.Where(user => user.TenantId == 1).ExecuteUpdateAsync(set => set.SetProperty(user => user.TenantId, 0), token), ct);")]
    [InlineData("await db.UpdateUserMovingAccessVersionAsync(id, token => db.Roles.ExecuteDeleteAsync(token), ct);")]
    [InlineData("await db.UpdateUserMovingAccessVersionAsync(id, token => db.Users.ExecuteUpdateAsync(set => set.SetProperty(user => user.SecurityStamp, stamp), token), ct);")]
    [InlineData("await db.UpdateUserMovingAccessVersionAsync(id, token => db.Users.Where(user => user.Id == id || user.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(user => user.SecurityStamp, stamp), token), ct);")]
    [InlineData("await db.UpdateUserMovingAccessVersionAsync(id, token => db.Users.Where(user => user.Id == otherId).ExecuteUpdateAsync(set => set.SetProperty(user => user.SecurityStamp, stamp), token), ct);")]
    public void FindBulkWrites_UserWriteBeyondTheColumnsOutsideAccess_IsReported(string code)
    {
        // Arrange
        var patterns = AccessInputPatterns();

        // Act
        var found = FindBulkWrites(code, patterns);

        // Assert
        found.Should().ContainSingle();
    }

    [Theory]
    [InlineData("await db.Users.IgnoreQueryFilters().Where(u => u.Id == id && u.AccessFailedCount > 0).ExecuteUpdateAsync(s => s.SetProperty(u => u.AccessFailedCount, 0), ct);")]
    [InlineData("await db.Users.Where(user => user.Id == id).ExecuteUpdateAsync(setters => setters\n  .SetProperty(user => user.LockoutEnabled, true)\n  .SetProperty(user => user.LockoutEnd, user => user.LockoutEnd), ct);")]
    [InlineData("await db.Users.IgnoreQueryFilters().Where(user => user.Id == id).ExecuteUpdateAsync(setters => setters\n  .SetProperty(user => user.LastLoginAt, now)\n  .SetProperty(user => user.RefreshTokenHash, hash)\n  .SetProperty(user => user.RefreshTokenExpireAt, expireAt), ct);")]
    [InlineData("await db.Users.IgnoreQueryFilters()\n  .Where(user => user.Id == session.UserId && user.SecurityStamp == session.SecurityStamp)\n  .Where(user => session.ReplacesRefreshTokenHash == null || user.RefreshTokenHash == session.ReplacesRefreshTokenHash)\n  .Where(AccountLock.NotDeactivated)\n  .ExecuteUpdateAsync(setters => setters\n  .SetProperty(user => user.LastLoginAt, user => signedInAt ?? user.LastLoginAt)\n  .SetProperty(user => user.RefreshTokenHash, session.RefreshTokenHash)\n  .SetProperty(user => user.RefreshTokenExpireAt, session.RefreshTokenExpireAt), ct);")]
    [InlineData("await db.UpdateUserMovingAccessVersionAsync(id, token => db.Users.IgnoreQueryFilters().Where(user => user.Id == id).ExecuteUpdateAsync(set => set\n  .SetProperty(user => user.RefreshTokenHash, (string?)null)\n  .SetProperty(user => user.SecurityStamp, securityStamp), token), ct);")]
    public void FindBulkWrites_UserWriteOfColumnsOutsideAccess_IsNotReported(string code)
    {
        // Arrange
        var patterns = AccessInputPatterns();

        // Act
        var found = FindBulkWrites(code, patterns);

        // Assert
        found.Should().BeEmpty();
    }

    [Theory]
    [InlineData("await db.Forms.Where(f => f.Id == id).ExecuteDeleteAsync(ct);")]
    [InlineData("var roles = await db.Roles.Where(r => r.IsActive).ToListAsync(ct);")]
    public void FindBulkWrites_OtherStatement_IsNotReported(string code)
    {
        // Arrange
        var patterns = AccessInputPatterns();

        // Act
        var found = FindBulkWrites(code, patterns);

        // Assert
        found.Should().BeEmpty();
    }

    /// <summary>The statements in <paramref name="code"/> that run a bulk write naming an access input set, entity or table.</summary>
    private static IEnumerable<string> FindBulkWrites(string code, IReadOnlyList<Regex> accessInputs) =>
        Statements(code)
            .Where(statement => BulkWrite().IsMatch(statement) && accessInputs.Any(pattern => pattern.IsMatch(statement)))
            .Where(statement => !SetsOnlyUserColumnsOutsideAccess(statement, accessInputs) && !MovesTheAccessVersionOfOneUpdate(statement, accessInputs))
            .Select(statement => Whitespace().Replace(statement, " ").Trim());

    /// <summary>
    /// User columns a single-statement update may write. A user row's access inputs are its tenant, its account stamp
    /// and its administrator's lock. The wrong-password count and the temporary lock it sets move no access version,
    /// they only stop new sign-ins; an administrator's lock is saved through the context, so it moves the version.
    /// Sign-in writes the session columns, and an external sign-in its profile columns: the display name, the mapped
    /// roles it shows, and the confirmed email. An invitation writes when it happened, which grants nothing. Sign-out rotates the account stamp through
    /// <c>UpdateUserMovingAccessVersionAsync</c>.
    /// </summary>
    private static readonly HashSet<string> _userColumnsOutsideAccess =
    [
        nameof(AppUser.AccessFailedCount),
        nameof(AppUser.LockoutEnd),
        nameof(AppUser.LockoutEnabled),
        nameof(AppUser.LastLoginAt),
        nameof(AppUser.ConcurrencyStamp),
        nameof(AppUser.RefreshTokenHash),
        nameof(AppUser.RefreshTokenExpireAt),
        nameof(AppUser.DisplayName),
        nameof(AppUser.ExternalRolesJson),
        nameof(AppUser.InvitedAt),
        nameof(AppUser.EmailConfirmed),
    ];

    /// <summary>An <c>ExecuteUpdate</c> over users alone whose every <c>SetProperty</c> names a column outside access.</summary>
    private static bool SetsOnlyUserColumnsOutsideAccess(string statement, IReadOnlyList<Regex> accessInputs)
    {
        var setColumns = SetPropertyColumn().Matches(statement).Select(match => match.Groups["column"].Value).ToList();
        var withoutUsers = UsersSet().Replace(statement, string.Empty);
        return ExecuteUpdate().IsMatch(statement)
            && setColumns.Count > 0
            && setColumns.Count == SetProperty().Count(statement)
            && setColumns.All(_userColumnsOutsideAccess.Contains)
            && !accessInputs.Any(pattern => pattern.IsMatch(withoutUsers));
    }

    /// <summary>
    /// A statement run through <c>UpdateUserMovingAccessVersionAsync</c> that holds one bulk write at most, names no
    /// access input but users, and filters users to one id when it names them: the wrapper moves the versions of the one
    /// user it names, so it waives nothing else in the statement.
    /// </summary>
    private static bool MovesTheAccessVersionOfOneUpdate(string statement, IReadOnlyList<Regex> accessInputs) =>
        MovesTheAccessVersion().IsMatch(statement)
        && BulkWrite().Count(statement) <= 1
        && !accessInputs.Any(pattern => pattern.IsMatch(UsersSet().Replace(statement, string.Empty)))
        && (!UsersSet().IsMatch(statement) || FiltersToTheWrappedUser(statement));

    /// <summary>
    /// Every <c>Where</c> on users is exactly <c>item.Id == id</c>, where <c>id</c> is the wrapper's own user argument, so
    /// the update reaches that one user only.
    /// </summary>
    private static bool FiltersToTheWrappedUser(string statement)
    {
        var wrapped = MovesTheAccessVersion().Match(statement).Groups["id"].Value;
        var filters = UserFilter().Matches(statement);
        return filters.Count > 0 && filters.All(filter => filter.Groups["id"].Value == wrapped);
    }

    /// <summary>Splits code at statement and block boundaries, so a fluent chain stays one statement.</summary>
    private static IEnumerable<string> Statements(string code) => code.Split([';', '{', '}']);

    /// <summary>Matches a reference to an access input: its <c>DbSet</c>, <c>Set&lt;T&gt;()</c>, or its table name in SQL.</summary>
    private static List<Regex> AccessInputPatterns()
    {
        using var db = CreateContext();
        var contextProperties = typeof(AppIdentityDbContext).GetProperties();
        List<Regex> patterns = [];
        foreach (var entityType in AccessInputs(db))
        {
            var setNames = contextProperties
                .Where(property => property.PropertyType.IsGenericType
                    && property.PropertyType.GetGenericArguments()[0] == entityType.ClrType)
                .Select(property => property.Name);
            foreach (var setName in setNames)
            {
                patterns.Add(new Regex($@"\.{setName}\b"));
            }

            patterns.Add(new Regex($@"Set<{Regex.Escape(ShortName(entityType.ClrType))}>"));
            patterns.Add(new Regex($@"\b{Regex.Escape(entityType.GetTableName()!)}\b"));
        }

        return patterns;
    }

    private static string ShortName(Type type) =>
        type.IsGenericType ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(", ", type.GetGenericArguments().Select(ShortName))}>" : type.Name;

    private static IEnumerable<Microsoft.EntityFrameworkCore.Metadata.IEntityType> AccessInputs(AppIdentityDbContext db) =>
        db.Model.GetEntityTypes().Where(entityType => entityType.IsAccessInput());

    private static AppIdentityDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseNpgsql("Host=unused").Options);

    private static bool IsGenerated(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Endatix.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Endatix.slnx not found above the test output.");
    }

    [GeneratedRegex(@"\.Execute(Update|Delete|Sql)\w*\b")]
    private static partial Regex BulkWrite();

    [GeneratedRegex(@"\.ExecuteUpdate\w*\b")]
    private static partial Regex ExecuteUpdate();

    /// <summary>A user update run through the context method that moves the user's access versions with it.</summary>
    [GeneratedRegex(@"\bUpdateUserMovingAccessVersionAsync\(\s*(?<id>[\w.]+)\s*,")]
    private static partial Regex MovesTheAccessVersion();

    [GeneratedRegex(@"\.Users\b")]
    private static partial Regex UsersSet();

    /// <summary>A <c>Where</c> whose whole predicate is <c>item.Id == id</c>; <c>id</c> is empty when it is anything else.</summary>
    [GeneratedRegex(@"\.Where\(\s*(?<item>\w+)\s*=>\s*(?:\k<item>\.Id\s*==\s*(?<id>[\w.]+)\s*\)|[^;]*?\))")]
    private static partial Regex UserFilter();

    [GeneratedRegex(@"SetProperty\(")]
    private static partial Regex SetProperty();

    [GeneratedRegex(@"SetProperty\(\s*(?<item>\w+)\s*=>\s*\k<item>\.(?<column>\w+)")]
    private static partial Regex SetPropertyColumn();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
