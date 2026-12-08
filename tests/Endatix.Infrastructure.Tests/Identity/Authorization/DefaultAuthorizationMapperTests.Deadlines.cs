namespace Endatix.Infrastructure.Tests.Identity.Authorization;

public sealed partial class DefaultAuthorizationMapperTests
{
    [Fact]
    public async Task MapToAppRolesAsync_TimeLimitedGrants_ReturnsCurrentPermissionsAndNextDeadline()
    {
        var now = DateTime.UtcNow.Date;
        _clock.Now.Returns(new DateTimeOffset(now));
        var role = CreateRole("Operators", "OPERATORS", isActive: true, isSystemDefined: false);
        Grant(role, "forms.view");
        Grant(role, "forms.edit", now.AddHours(1));
        Grant(role, "themes.view", now);
        _roles.Add(role);
        UpdateRolesQueryable();
        _roleManager.NormalizeKey("Operators").Returns("OPERATORS");

        var result = await _mapper.MapToAppRolesAsync(["ops"], new() { ["ops"] = "Operators" }, TENANT_ID, TestContext.Current.CancellationToken);

        result.Permissions.Should().BeEquivalentTo("forms.view", "forms.edit");
        result.ExpiresAt.Should().Be(now.AddHours(1));
    }

    [Fact]
    public async Task MapToAppRolesAsync_PermissionAlsoGrantedWithoutDeadline_HasNoDeadline()
    {
        var now = DateTime.UtcNow.Date;
        _clock.Now.Returns(new DateTimeOffset(now));
        var operators = CreateRole("Operators", "OPERATORS", isActive: true, isSystemDefined: false);
        Grant(operators, "forms.view");
        var reviewers = CreateRole("Reviewers", "REVIEWERS", isActive: true, isSystemDefined: false);
        Grant(reviewers, "forms.view", now.AddMinutes(5));
        _roles.Add(operators);
        _roles.Add(reviewers);
        UpdateRolesQueryable();
        _roleManager.NormalizeKey("Operators").Returns("OPERATORS");
        _roleManager.NormalizeKey("Reviewers").Returns("REVIEWERS");

        var result = await _mapper.MapToAppRolesAsync(["ops", "rev"],
            new() { ["ops"] = "Operators", ["rev"] = "Reviewers" }, TENANT_ID, TestContext.Current.CancellationToken);

        result.Permissions.Should().BeEquivalentTo("forms.view");
        result.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task MapToAppRolesAsync_PermissionGrantedByTwoDeadlines_EndsAtTheLaterOne()
    {
        var now = DateTime.UtcNow.Date;
        _clock.Now.Returns(new DateTimeOffset(now));
        var operators = CreateRole("Operators", "OPERATORS", isActive: true, isSystemDefined: false);
        Grant(operators, "forms.view", now.AddMinutes(5));
        Grant(operators, "forms.edit", now.AddHours(2));
        var reviewers = CreateRole("Reviewers", "REVIEWERS", isActive: true, isSystemDefined: false);
        Grant(reviewers, "forms.view", now.AddHours(1));
        _roles.Add(operators);
        _roles.Add(reviewers);
        UpdateRolesQueryable();
        _roleManager.NormalizeKey("Operators").Returns("OPERATORS");
        _roleManager.NormalizeKey("Reviewers").Returns("REVIEWERS");

        var result = await _mapper.MapToAppRolesAsync(["ops", "rev"],
            new() { ["ops"] = "Operators", ["rev"] = "Reviewers" }, TENANT_ID, TestContext.Current.CancellationToken);

        result.Permissions.Should().BeEquivalentTo("forms.view", "forms.edit");
        result.ExpiresAt.Should().Be(now.AddHours(1));
    }

    [Fact]
    public async Task MapToAppRolesAsync_DeletedGrantWithEarlierDeadline_IsIgnored()
    {
        var now = DateTime.UtcNow.Date;
        _clock.Now.Returns(new DateTimeOffset(now));
        var role = CreateRole("Operators", "OPERATORS", isActive: true, isSystemDefined: false);
        Grant(role, "forms.view");
        Grant(role, "forms.edit", now.AddMinutes(5));
        role.RolePermissions.Single(grant => grant.ExpiresAt is not null).Delete();
        _roles.Add(role);
        UpdateRolesQueryable();
        _roleManager.NormalizeKey("Operators").Returns("OPERATORS");

        var result = await _mapper.MapToAppRolesAsync(["ops"], new() { ["ops"] = "Operators" }, TENANT_ID, TestContext.Current.CancellationToken);

        result.Permissions.Should().BeEquivalentTo("forms.view");
        result.ExpiresAt.Should().BeNull();
    }
}
