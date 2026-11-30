using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
public sealed class OAuthProductRoutesFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    [Fact]
    public void Only_reviewed_product_operations_admit_a_delegated_bearer()
    {
        var endpoints = fixture.Factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();
        var identity = Assert.Single(endpoints, endpoint => endpoint.Metadata.Contains(AuthSchemes.OAuthIdentityLookup));
        Assert.Equal("api/auth/me", identity.RoutePattern.RawText!.TrimStart('/'));
        Assert.Equal("GET", Assert.Single(identity.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods));
        List<string> operations = [];
        foreach (var endpoint in endpoints)
        {
            if (endpoint.Metadata.GetMetadata<OAuthProductScope>() is not { } scope)
            {
                continue;
            }

            Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
            Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>());
            var method = Assert.Single(endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
            operations.Add($"{method} {endpoint.RoutePattern.RawText!.TrimStart('/')} {scope.Name}");
        }
        Assert.Equal(_admitted.Order(), operations.Order());
    }

    private static readonly string[] _admitted =
    [
        "GET api/forms/{formId}/draft forms:read",
        "GET api/forms/{formId}/draft/diff forms:read",
        "POST api/forms/{formId}/draft/checks forms:read",
        "GET api/forms/{formId}/submissions submissions:read",
        "GET api/forms/{formId}/submissions/stats submissions:read",
        "POST api/forms/{formId}/submissions/{submissionId}/status submissions:write",
        "GET api/webhooks/events webhooks:read",
        "GET api/forms/{formId:long}/webhooks/subscriptions webhooks:read",
        "GET api/tenant-settings/webhooks/subscriptions webhooks:read",
        "GET api/forms/{formId:long}/webhooks/{destinationKey}/deliveries webhooks:read",
        "GET api/tenant-settings/webhooks/{destinationKey}/deliveries webhooks:read",
        "POST api/forms/{formId}/webhooks/test webhooks:test",
        "POST api/tenant-settings/webhooks/test webhooks:test",
        "POST api/forms/{formId:long}/webhooks/subscriptions webhooks:manage",
        "POST api/tenant-settings/webhooks/subscriptions webhooks:manage",
        "DELETE api/forms/{formId:long}/webhooks/subscriptions/{eventName}/{destinationKey} webhooks:manage",
        "DELETE api/tenant-settings/webhooks/subscriptions/{eventName}/{destinationKey} webhooks:manage"
    ];
}
