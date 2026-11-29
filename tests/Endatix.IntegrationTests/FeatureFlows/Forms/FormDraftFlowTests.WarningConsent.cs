using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string EXTENSION_WARNING = "extension/warning";
    private static readonly string[] _legacyReviewKeys = [EXTENSION_WARNING];

    [Theory]
    [InlineData("null")]
    [InlineData("""{"key":"","reviewToken":"token"}""")]
    [InlineData("""{"key":"key"}""")]
    [InlineData("""{"key":"key","reviewToken":" "}""")]
    public async Task A_malformed_finding_proof_is_rejected_at_admission(string malformedProof)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableScheduledPublication);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        using var response = await client.PostAsJsonAsync(form + "/publications", new
        {
            partials = new { policy = "keep_all" },
            acknowledgedFindings = Array.Empty<string>(),
            acknowledgedFindingProofs = new[] { JsonSerializer.Deserialize<JsonElement>(malformedProof) }
        }, Cancellation);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Saved_format_rename_keeps_consent_but_a_scope_edit_after_admission_refuses_it()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(admin);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            EnableScheduledPublication(builder);
            builder.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var format = await CreateReviewCsvAsync(client);
        await SaveVersionAsync(client, form, """{"elements":[{"type":"text","name":"Id"},{"type":"text","name":"other"}]}""");
        var before = await PublicationRowsAsync(host.Services, form);
        var reviewed = ReviewProofs(await RunConsentPreviewAsync(client, form, host.Services));
        Assert.Contains(reviewed, proof => proof.Key.StartsWith($"export/name-collision:{FormId(format)}/", StringComparison.Ordinal));

        using var renamed = await client.PatchAsJsonAsync(format, new { name = "Renamed Review CSV" }, Cancellation);
        renamed.EnsureSuccessStatusCode();
        Assert.Equal(reviewed, ReviewProofs(await RunConsentPreviewAsync(client, form, host.Services)));
        using var admitted = await SubmitConsentAsync(client, form, reviewed);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        using var changed = await client.PatchAsJsonAsync(format, new { settings = new { includeTestSubmissions = true } }, Cancellation);
        changed.EnsureSuccessStatusCode();

        var refused = await DeliverConsentAsync(client, admitted, host.Services);
        var current = ReviewProofs(refused);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(reviewed.Select(proof => proof.Key), current.Select(proof => proof.Key));
        Assert.NotEqual(reviewed.Select(proof => proof.ReviewToken), current.Select(proof => proof.ReviewToken));
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
        using var retry = await SubmitConsentAsync(client, form, current);
        Assert.Equal("completed", (await DeliverConsentAsync(client, retry, host.Services)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("checking")]
    [InlineData("committing")]
    public async Task A_legacy_receipt_with_only_warning_keys_cannot_write_live(string state)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var warning = new MutableReviewWarning();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(builder => ConfigureScheduledWarning(builder, warning));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var before = await PublicationRowsAsync(host.Services, form);
        using var admitted = await SubmitConsentAsync(client, form, []);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        var location = admitted.Headers.Location!;
        var operation = FormId(location.OriginalString);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var legacyKeys = JsonSerializer.Serialize(_legacyReviewKeys);
            await db.FormPublications.Where(receipt => receipt.Id == operation).ExecuteUpdateAsync(setters => setters
                .SetProperty(receipt => receipt.Status, state)
                .SetProperty(receipt => receipt.AcknowledgedFindings, legacyKeys)
                .SetProperty(receipt => receipt.AcknowledgedFindingProofsJson, (string?)null), Cancellation);
        }
        var job = state == "committing" ? "FormPublicationCommit" : "FormPublicationCheck";
        Assert.True((await DeliverPublicationJobAsync(host.Services, (FormId(form), operation), job)).IsSuccess);

        var refused = await client.GetFromJsonAsync<JsonElement>(location, Cancellation);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
        Assert.Equal(state == "committing" ? 0 : 1, warning.Executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consent_tracks_the_warning_the_worker_evaluates_without_replacing_the_frozen_draft(bool changeMeaning)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var warning = new MutableReviewWarning();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(builder => ConfigureScheduledWarning(builder, warning));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var before = await PublicationRowsAsync(host.Services, form);
        var proof = ProofOf(await RunConsentPreviewAsync(client, form, host.Services));
        Assert.Equal(proof, ProofOf(await RunConsentPreviewAsync(client, form, host.Services)));
        await VerifyLegacyInputsRefuseAsync(client, form, (proof, host.Services));
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));

        using var admitted = await SubmitConsentAsync(client, form, [proof]);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        warning.Meaning = changeMeaning ? "second" : "first";
        await using var restarted = factory.WithWebHostBuilder(builder => ConfigureScheduledWarning(builder, warning));
        var result = await DeliverConsentAsync(client, admitted, restarted.Services);
        if (!changeMeaning)
        {
            await VerifyFrozenCommitAsync(host.Services, result);
            return;
        }

        Assert.Equal("refused", result.GetProperty("status").GetString());
        await VerifyFrozenRefusalAsync(host.Services, admitted.Headers.Location!, proof);
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
        var current = ProofOf(result);
        Assert.Equal(proof.Key, current.Key);
        Assert.NotEqual(proof.ReviewToken, current.ReviewToken);
        using var retry = await SubmitConsentAsync(client, form, [current]);
        await VerifyFrozenCommitAsync(host.Services, await DeliverConsentAsync(client, retry, host.Services));
    }

    private static void ConfigureScheduledWarning(IWebHostBuilder builder, MutableReviewWarning warning)
    {
        EnableScheduledPublication(builder);
        builder.ConfigureTestServices(services => services.AddSingleton<IFormPublicationStage>(warning));
    }

    private static async Task<string> CreateReviewCsvAsync(HttpClient client)
    {
        using var created = await client.PostAsJsonAsync("/api/settings/export-formats",
            new { name = "Review CSV", exportTarget = "Submissions", deliveryFormat = "Csv", profile = "Native" }, Cancellation);
        created.EnsureSuccessStatusCode();
        var savedFormat = await created.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        return $"/api/settings/export-formats/{savedFormat.GetProperty("id").GetString()}";
    }

    private static async Task VerifyLegacyInputsRefuseAsync(HttpClient client, string form, (ReviewedWarning Proof, IServiceProvider Services) review)
    {
        using var alternate = await client.PostAsJsonAsync(form + "/publications", new
        {
            partials = new { policy = "keep_all" },
            acknowledgedFindings = Array.Empty<string>(),
            acknowledgedWarnings = new[] { review.Proof }
        }, Cancellation);
        var unconsented = await DeliverConsentAsync(client, alternate, review.Services);
        Assert.Equal("refused", unconsented.GetProperty("status").GetString());
        Assert.Equal(review.Proof, ProofOf(unconsented));

        using var keyOnly = await client.PostAsJsonAsync(form + "/publications", new
        {
            partials = new { policy = "keep_all" },
            acknowledgedFindings = new[] { review.Proof.Key }
        }, Cancellation);
        Assert.Equal("refused", (await DeliverConsentAsync(client, keyOnly, review.Services)).GetProperty("status").GetString());
    }

    private static async Task VerifyFrozenRefusalAsync(IServiceProvider services, Uri location, ReviewedWarning proof)
    {
        using var receiptScope = services.CreateScope();
        var db = receiptScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var refusedId = FormId(location.OriginalString);
        var receipt = await db.FormPublications.SingleAsync(publication => publication.Id == refusedId, Cancellation);
        Assert.Equal("Checked", receipt.Note);
        Assert.Equal(EDITED, receipt.JsonData);
        var stored = Assert.Single(JsonSerializer.Deserialize<ReviewedWarning[]>(receipt.AcknowledgedFindingProofsJson!)!);
        Assert.Equal(proof, stored);
    }

    private sealed record ReviewedWarning(string Key, string ReviewToken);

    private static ReviewedWarning ProofOf(JsonElement receipt)
    {
        var warning = Assert.Single(receipt.GetProperty("findings").GetProperty("findings").EnumerateArray());
        return ReviewProof(warning);
    }

    private static ReviewedWarning[] ReviewProofs(JsonElement receipt) => receipt.GetProperty("findings").GetProperty("findings")
        .EnumerateArray().Where(finding => finding.GetProperty("requiresAck").GetBoolean() && !finding.GetProperty("blocking").GetBoolean())
        .Select(ReviewProof).ToArray();

    private static ReviewedWarning ReviewProof(JsonElement warning)
    {
        var token = warning.GetProperty("reviewToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(token));
        return new(warning.GetProperty("key").GetString()!, token);
    }

    private static async Task<JsonElement> RunConsentPreviewAsync(HttpClient client, string form, IServiceProvider services)
    {
        var location = await StartCheckAsync(client, form, refresh: true);
        Assert.True((await DeliverPublicationJobAsync(services, (FormId(form), FormId(location.OriginalString)), "FormPublicationCheck")).IsSuccess);
        return await client.GetFromJsonAsync<JsonElement>(form + "/publications/latest-check", Cancellation);
    }

    private static Task<HttpResponseMessage> SubmitConsentAsync(HttpClient client, string form, ReviewedWarning[] warnings) =>
        client.PostAsJsonAsync(form + "/publications", new
        {
            partials = new { policy = "keep_all" },
            acknowledgedFindings = Array.Empty<string>(),
            acknowledgedFindingProofs = warnings,
            note = "Checked"
        }, Cancellation);

    private static async Task<JsonElement> DeliverConsentAsync(HttpClient client, HttpResponseMessage admitted, IServiceProvider services)
    {
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        var location = admitted.Headers.Location!;
        var start = await admitted.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var key = (long.Parse(start.GetProperty("formId").GetString()!), FormId(location.OriginalString));
        Assert.True((await DeliverPublicationJobAsync(services, key, "FormPublicationCheck")).IsSuccess);
        Assert.True((await DeliverPublicationJobAsync(services, key, "FormPublicationCommit")).IsSuccess);
        return await client.GetFromJsonAsync<JsonElement>(location, Cancellation);
    }

    private sealed class MutableReviewWarning : IFormPublicationStage
    {
        internal string Meaning { get; set; } = "first";
        internal int Executions { get; private set; }
        public PublicationPhase Phase => PublicationPhase.BeforeCommit;
        public int Order => 1;

        public Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken)
        {
            Executions++;
            var warning = new FormCheckFinding(EXTENSION_WARNING, EXTENSION_WARNING, "warning", false, true,
                "Review this finding.", new(), JsonSerializer.SerializeToElement(new { meaning = Meaning }));
            return Task.FromResult(Result<FormCheckReport?>.Success(
                new(publication.DraftVersion.ToString(), publication.ContentHash, "warn", [warning])));
        }
    }
}
