using System.Buffers.Text;
using System.Text.Json;
using Endatix.Infrastructure.Builders;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Builders;

public partial class InfrastructureSecurityBuilderTests
{
    [Theory]
    [InlineData("Bearer", "endatix-api", AuthSchemes.EndatixJwt)]
    [InlineData("bEaReR", "edx_res_auth", AuthSchemes.EndatixReBac)]
    [InlineData("bearer", "https://accounts.google.com", "Google")]
    [InlineData("Bearer", "https://accounts.google.com", "Google")]
    [InlineData("Basic", "https://accounts.google.com", AuthSchemes.EndatixJwt)]
    public void MultiJwt_routes_the_bearer_by_registered_issuer(string scheme, string issuer, string expected)
    {
        CreateBuilderWithMockConfig().UseDefaults().AddGoogleAuthProvider().Build();
        using var services = _services.BuildServiceProvider();
        using var request = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = request.ServiceProvider };
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { iss = issuer }));
        context.Request.Headers.Authorization = $"{scheme}   e30.{payload}.fixture";
        var options = services.GetRequiredService<IOptionsMonitor<PolicySchemeOptions>>()
            .Get(InfrastructureSecurityBuilder.MULTI_JWT_SCHEME_NAME);
        Assert.Equal(expected, options.ForwardDefaultSelector!(context));
    }
}
