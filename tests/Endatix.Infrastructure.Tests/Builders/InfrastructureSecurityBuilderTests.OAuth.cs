namespace Endatix.Infrastructure.Tests.Builders;

public partial class InfrastructureSecurityBuilderTests
{
    private const string OAUTH = "Endatix:Auth:Providers:EndatixOAuth:";

    [Theory]
    [InlineData("http://issuer.example/")]
    [InlineData("https://issuer.example/?tenant=1")]
    [InlineData("https://accounts.google.com")]
    public void Build_UnsafeOrConflictingOAuthIssuer_RefusesConfiguration(string issuer)
    {
        // Arrange
        var builder = CreateBuilderWithMockConfig(new()
        {
            [OAUTH + "Enabled"] = "true",
            [OAUTH + "Issuer"] = issuer,
            [OAUTH + "Resource"] = "https://api.example/"
        });
        builder.UseDefaults().AddGoogleAuthProvider();

        // Act
        var error = Record.Exception(() => builder.Build());

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("issuer", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
