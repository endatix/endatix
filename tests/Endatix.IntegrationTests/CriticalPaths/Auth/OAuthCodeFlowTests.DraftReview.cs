extern alias EndatixWebHost;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.IntegrationTests.FeatureFlows.Forms;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthCodeFlowTests
{
    [Fact]
    public async Task Draft_confirmation_and_OAuth_consent_cannot_stand_in_for_each_other()
    {
        await using var forms = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(forms);
        var review = await journey.DisplayAsync();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var signing = OAuthResourceValidationTests.Certificate(directory, "signing");
            using var encryption = OAuthResourceValidationTests.Certificate(directory, "encryption");
            var account = await CurrentAccountAsync(journey.Reviewer);
            var reviewKey = forms.SigningKey.ExportSubjectPublicKeyInfoPem();
            await using var approved = PairedHost(directory, reviewKey, new SyntheticConsent(account));
            using var delegated = approved.CreateClient(ClientOptions());
            var pair = await LoginAsync(delegated);
            delegated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pair.Access);
            Assert.Equal(account, await CurrentAccountAsync(delegated));
            await AssertIdentityOnlyCannotPrepareAsync(delegated, journey);
            using var refused = await journey.ConfirmAsync(review, delegated);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

            await using var noApprover = PairedHost(directory, reviewKey, null);
            using var native = noApprover.CreateClient(ClientOptions());
            native.DefaultRequestHeaders.Authorization = journey.Reviewer.DefaultRequestHeaders.Authorization;
            await AssertFormsProofCannotIssueCodeAsync(native, journey, review);
            using var confirmed = await journey.ConfirmAsync(review, native);
            confirmed.EnsureSuccessStatusCode();
            var receipt = await confirmed.Content.ReadFromJsonAsync<DraftReviewView>(Ct);
            Assert.Equal("saved", receipt!.Status);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static async Task AssertIdentityOnlyCannotPrepareAsync(HttpClient client, DraftReviewJourney journey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{journey.DraftPath}/reviews");
        request.Headers.IfMatch.ParseAdd("\"0\"");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        request.Content = JsonContent.Create(new { operationsJson = DraftReviewJourney.UnchangedOperations, jsonData = DraftReviewJourney.Published });
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    private static async Task AssertFormsProofCannotIssueCodeAsync(HttpClient native, DraftReviewJourney journey, DraftReviewView review)
    {
        var before = await native.GetFromJsonAsync<DraftReviewView>($"{journey.DraftPath}/reviews/{review.ReviewId}", Ct);
        Assert.Equal("pending", before!.Status);
        var assertion = journey.Assertion(review, native.DefaultRequestHeaders.Authorization!.Parameter!);
        native.DefaultRequestHeaders.Add("Endatix-Review-Assertion", assertion);
        var denied = await AuthorizationResponseAsync(native, Pkce());
        Assert.Equal("access_denied", denied.Error);
        native.DefaultRequestHeaders.Remove("Endatix-Review-Assertion");
    }

    private WebApplicationFactory<EndatixWebHost::Program> PairedHost(DirectoryInfo directory, string reviewKey, IOAuthConsent? approval)
    {
        var factory = (EndatixWebApplicationFactory)fixture.Factory;
        return factory.WithWebHostBuilder(builder =>
        {
            ConfigureIssuer(builder, directory);
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Scoped(_ => new ReviewConsentVerifier(new("fixture-api", "fixture-hub", reviewKey))));
                if (approval is not null)
                {
                    services.AddSingleton(approval);
                }
            });
        });
    }

    private static async Task<ApprovedHomeLogin> CurrentAccountAsync(HttpClient client)
    {
        var identity = await client.GetFromJsonAsync<JsonElement>("/api/auth/me", Ct);
        return new(long.Parse(identity.GetProperty("userId").ToString(), CultureInfo.InvariantCulture),
            long.Parse(identity.GetProperty("tenantId").ToString(), CultureInfo.InvariantCulture));
    }
}
