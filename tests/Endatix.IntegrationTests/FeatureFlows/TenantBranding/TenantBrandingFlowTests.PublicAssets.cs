using System.Net;

namespace Endatix.IntegrationTests.FeatureFlows.TenantBranding;

public sealed partial class TenantBrandingFlowTests
{
    [Fact]
    public async Task The_public_answer_has_the_accent_without_the_assets()
    {
        // Arrange
        await using BrandingWebHost host = new(fixture);
        var (world, admin) = await TenantAdminAsync(host);
        using var anonymous = world.AnonymousClient();
        var icon = $"t/{world.Tenants[0].Id}/brand/icon.png";
        var brand = """{"version":1,"assets":{"icon":"ICON"},"tokens":{"color":{"primary":{"$type":"color","$value":"#0052d1"}}}}"""
            .Replace("ICON", icon, StringComparison.Ordinal);

        // Act
        using var published = await SendAsync(admin, Publish(brand), "\"0\"");
        var publicBrand = (await PublicTenantAsync(anonymous, await ShortUrlAsync(world))).GetProperty("branding");

        // Assert
        published.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(published)).GetProperty("published").GetProperty("assets").GetProperty("icon").GetString()
            .Should().Be(icon);
        AccentOf(publicBrand).Should().Be("#0052d1");
        publicBrand.TryGetProperty("assets", out _).Should().BeFalse();
    }
}
