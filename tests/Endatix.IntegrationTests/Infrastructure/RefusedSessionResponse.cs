using System.Net;
using System.Text.Json.Nodes;

namespace Endatix.IntegrationTests.Infrastructure;

/// <summary>The response contract of a refused session: the status, a problem body, its status and its detail.</summary>
internal static class RefusedSessionResponse
{
    private const string ENDED = "This session has ended. Sign in again.";
    private const string UNAVAILABLE = "The account could not be read. Try again shortly.";

    /// <summary>401 with the session-ended problem body.</summary>
    public static Task AssertEndedAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        AssertProblemAsync(response, HttpStatusCode.Unauthorized, ENDED, cancellationToken);

    /// <summary>503 with the account-unavailable problem body and no challenge.</summary>
    public static async Task AssertUnavailableAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, UNAVAILABLE, cancellationToken);
        Assert.Empty(response.Headers.WwwAuthenticate);
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response, HttpStatusCode status, string detail, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.StatusCode == status, $"Expected {(int)status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonNode.Parse(body);
        Assert.Equal((int)status, problem?["status"]?.GetValue<int>());
        Assert.Equal(detail, problem?["detail"]?.GetValue<string>());
    }
}
