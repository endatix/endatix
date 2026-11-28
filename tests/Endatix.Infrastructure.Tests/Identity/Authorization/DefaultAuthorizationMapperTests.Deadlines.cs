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
}
