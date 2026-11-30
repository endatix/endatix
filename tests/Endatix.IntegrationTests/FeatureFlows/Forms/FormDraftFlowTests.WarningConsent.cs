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

    [Fact]
    public async Task Publishing_a_reviewed_draft_requires_its_own_warning_proof_and_preserves_the_draft_receipt()
    {
        await using var reviewHost = new DraftReviewHost(fixture);
        using var journey = await DraftReviewJourney.StartAsync(reviewHost);
        var review = await journey.DisplayAsync();
        using var saved = await journey.ConfirmAsync(review, journey.Reviewer);
        var receipt = await saved.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<DraftReviewView>(Cancellation);

        var form = $"/api/forms/{journey.FormId}";
        var warning = new MutableReviewWarning();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(builder => ConfigureScheduledWarning(builder, warning));
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = journey.Reviewer.DefaultRequestHeaders.Authorization;
        publisher.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{receipt!.Version}\"");
        var before = await PublicationRowsAsync(host.Services, form);
        var proof = ProofOf(await RunConsentPreviewAsync(publisher, form, host.Services));
        using var admitted = await SubmitConsentAsync(publisher, form, [proof]);
        warning.Meaning = "amended";
        var refused = await DeliverConsentAsync(publisher, admitted, host.Services);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));

        var current = ProofOf(refused);
        Assert.Equal(proof.Key, current.Key);
        Assert.NotEqual(proof.ReviewToken, current.ReviewToken);
        using var retry = await SubmitConsentAsync(publisher, form, [current]);
        Assert.Equal("completed", (await DeliverConsentAsync(publisher, retry, host.Services)).GetProperty("status").GetString());
        Assert.Equal(receipt, await journey.Initiator.GetFromJsonAsync<DraftReviewView>(
            $"{journey.DraftPath}/reviews/{review.ReviewId}", Cancellation));
    }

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
        await SaveVersionAsync(client, form, """{"pages":[{"elements":[{"type":"text","name":"Id"},{"type":"text","name":"other"}]}]}""");
        var before = await PublicationRowsAsync(host.Services, form);
        var preview = await RunConsentPreviewAsync(client, form, host.Services);
        var reviewed = ReviewProofs(preview);
        var targeted = Assert.Single(reviewed, proof => proof.Key.StartsWith($"export/name-collision:{FormId(format)}/", StringComparison.Ordinal));
        AssertHasGroupedSibling(preview, targeted);

        using var renamed = await client.PatchAsJsonAsync(format, new { name = "Renamed Review CSV" }, Cancellation);
        renamed.EnsureSuccessStatusCode();
        var renamedReview = ReviewProofs(await RunConsentPreviewAsync(client, form, host.Services));
        Assert.Equal(reviewed, renamedReview);
        using var admitted = await SubmitConsentAsync(client, form, renamedReview);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        using var changed = await client.PatchAsJsonAsync(format, new { settings = new { includeTestSubmissions = true } }, Cancellation);
        changed.EnsureSuccessStatusCode();

        var refused = await DeliverConsentAsync(client, admitted, host.Services);
        var current = ReviewProofs(refused);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(renamedReview.Select(proof => proof.Key), current.Select(proof => proof.Key));
        Assert.NotEqual(targeted.ReviewToken, Assert.Single(current, proof => proof.Key == targeted.Key).ReviewToken);
        Assert.Equal(renamedReview.Where(proof => proof.Key != targeted.Key), current.Where(proof => proof.Key != targeted.Key));
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
        using var retry = await SubmitConsentAsync(client, form, current);
        Assert.Equal("completed", (await DeliverConsentAsync(client, retry, host.Services)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("message")]
    [InlineData("data")]
    [InlineData("duplicate")]
    public async Task Custom_definition_check_cannot_authorize_changed_findings_with_fixed_review_details(string change)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var check = new MisleadingDefinitionCheck();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            EnableScheduledPublication(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<IFormDefinitionCheck>(check));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var before = await PublicationRowsAsync(host.Services, form);
        var proof = ProofOf(await RunConsentPreviewAsync(client, form, host.Services));
        using var admitted = await SubmitConsentAsync(client, form, [proof]);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        check.Change = change;

        var refused = await DeliverConsentAsync(client, admitted, host.Services);

        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
        var current = ReviewProofs(refused);
        Assert.All(current, pair => Assert.Equal(proof.Key, pair.Key));
        Assert.Contains(current, pair => pair.ReviewToken != proof.ReviewToken);
        if (change == "duplicate")
        {
            Assert.Contains(refused.GetProperty("findings").GetProperty("findings").EnumerateArray(),
                finding => finding.GetProperty("key").GetString() == "publication/ambiguous-warning");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shoji_csv_review_uses_effective_settings_for_collisions_and_incomplete_checks(bool incomplete)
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
        var format = await CreateReviewCsvAsync(client, "Shoji");
        await SaveVersionAsync(client, form, ShojiReviewDefinition(incomplete));
        var initial = ReviewProofs(await RunConsentPreviewAsync(client, form, host.Services));
        var target = incomplete ? "export/check-incomplete:MaxColumns" : $"export/name-collision:{FormId(format)}/";
        var reviewed = Assert.Single(initial, pair => pair.Key.StartsWith(target, StringComparison.Ordinal));

        await SetReviewCsvSettingsAsync(client, format, ("--", false));
        Assert.Equal(initial, ReviewProofs(await RunConsentPreviewAsync(client, form, host.Services)));
        await SetReviewCsvSettingsAsync(client, format, incomplete ? ("++", false) : ("--", true));

        var changed = ReviewProofs(await RunConsentPreviewAsync(client, form, host.Services));
        var current = Assert.Single(changed, pair => pair.Key == reviewed.Key);
        Assert.NotEqual(reviewed.ReviewToken, current.ReviewToken);
        Assert.Equal(initial.Where(pair => pair.Key != reviewed.Key), changed.Where(pair => pair.Key != current.Key));
    }

    private static string ShojiReviewDefinition(bool incomplete) => incomplete
        ? JsonSerializer.Serialize(new { elements = Enumerable.Range(1, 16_001).Select(i => new { type = "text", name = $"q{i}" }) })
        : """{"pages":[{"elements":[{"type":"slider","name":"s","sliderType":"range"},{"type":"text","name":"s--min"}]}]}""";

    private static void AssertHasGroupedSibling(JsonElement preview, ReviewedWarning targeted)
    {
        var groups = preview.GetProperty("findings").GetProperty("findings").EnumerateArray()
            .Where(finding => finding.TryGetProperty("group", out var group) && group.ValueKind == JsonValueKind.Object)
            .ToLookup(finding => finding.GetProperty("group").GetProperty("key").GetString());
        var targetGroup = Assert.Single(groups, group => group.Any(finding => finding.GetProperty("key").GetString() == targeted.Key));
        Assert.Contains(targetGroup, finding => finding.GetProperty("key").GetString() != targeted.Key);
    }

    private static async Task SetReviewCsvSettingsAsync(HttpClient client, string format, (string Separator, bool IncludeTestSubmissions) settings)
    {
        using var response = await client.PatchAsJsonAsync(format,
            new { settings = new { keySeparator = settings.Separator, includeTestSubmissions = settings.IncludeTestSubmissions } }, Cancellation);
        response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("queued", null)]
    [InlineData("checking", null)]
    [InlineData("committing", null)]
    [InlineData("committing", 1)]
    public async Task A_legacy_receipt_with_only_warning_keys_cannot_write_live(string state, int? priorPolicy)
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
                .SetProperty(receipt => receipt.CheckedConsentVersion, priorPolicy)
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

    private static async Task<string> CreateReviewCsvAsync(HttpClient client, string profile = "Native")
    {
        using var created = await client.PostAsJsonAsync("/api/settings/export-formats",
            new { name = "Review CSV", exportTarget = "Submissions", deliveryFormat = "Csv", profile, settings = new { keySeparator = "__" } }, Cancellation);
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

    private sealed class MisleadingDefinitionCheck : IFormDefinitionCheck
    {
        private static readonly FindingReviewDetails _details = new(JsonSerializer.SerializeToElement(new { meaning = "fixed" }), []);
        internal string? Change { get; set; }
        public string Code => EXTENSION_WARNING;
        public FormCheckStage Stage => FormCheckStage.Publication;

        public Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken)
        {
            FormCheckFinding original = new(EXTENSION_WARNING, EXTENSION_WARNING, "warning", false, true, "Original message", new(),
                JsonSerializer.SerializeToElement(new { meaning = "original" }))
            { ReviewDetails = _details };
            IReadOnlyList<FormCheckFinding> findings = Change switch
            {
                "message" => [original with { Message = "Changed message" }],
                "data" => [original with { Data = JsonSerializer.SerializeToElement(new { meaning = "changed" }) }],
                "duplicate" => [original, original with { Message = "Conflicting message" }],
                _ => [original]
            };
            return Task.FromResult(findings);
        }
    }
}
