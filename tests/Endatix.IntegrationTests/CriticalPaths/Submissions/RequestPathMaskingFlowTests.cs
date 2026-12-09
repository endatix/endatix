using System.Net;
using System.Text;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// An error answer names the request by its route parameters, not by a path that carries a token
/// in the real route table: the problem's <c>instance</c> keeps the form id and masks the token.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class RequestPathMaskingFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SECRET = "s3cr3t-value-0123456789abcdef";

    [Theory]
    [InlineData("GET", "/api/forms/12/submissions/by-token/{0}", "/api/forms/12/submissions/by-token/{submissionToken}")]
    [InlineData("PATCH", "/api/forms/12/submissions/by-token/{0}", "/api/forms/12/submissions/by-token/{submissionToken}")]
    [InlineData("GET", "/api/forms/12/submissions/by-access-token/{0}", "/api/forms/12/submissions/by-access-token/{token}")]
    [InlineData("PATCH", "/api/forms/12/submissions/by-access-token/{0}", "/api/forms/12/submissions/by-access-token/{token}")]
    [InlineData("POST", "/api/forms/12/audience/links/{0}/redeem", "/api/forms/12/audience/links/{token}/redeem")]
    public async Task Error_answer_for_a_token_route_masks_the_token_in_instance(string method, string pathFormat, string expectedInstance)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var anonymous = world.AnonymousClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), string.Format(pathFormat, SECRET))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };

        // Act
        using var response = await anonymous.SendAsync(request, ct);

        // Assert
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(SECRET, body, StringComparison.Ordinal);
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(expectedInstance, problem.RootElement.GetProperty("instance").GetString());
    }
}
