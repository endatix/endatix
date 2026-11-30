using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private static readonly string[] _creatorRoles = ["Creator"];

    private sealed record ReceiptCall(HttpClient Client, string Form, Guid Key)
    {
        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string version, object body)
        {
            var suffix = method == HttpMethod.Post ? "/receipt" : "";
            using var request = new HttpRequestMessage(method, $"{Form}/draft{suffix}") { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", Key.ToString());
            request.Headers.IfMatch.ParseAdd(version);
            return await Client.SendAsync(request, Cancellation);
        }
    }

    private async Task<ReceiptCall> CreateReceiptCallAsync(HttpClient client)
    {
        var form = await CreateFormAsync(client);
        await ObserveBaselineAsync(client, form);
        client.DefaultRequestHeaders.IfMatch.Clear();
        return new ReceiptCall(client, form, Guid.NewGuid());
    }

    [Fact]
    public async Task A_downgrade_cannot_erase_the_baseline_of_an_accepted_draft_receipt()
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor, services: own.Services);
        await ObserveBaselineAsync(editor, form);
        var call = new ReceiptCall(editor, form, Guid.NewGuid());
        var body = new { jsonData = PUBLISHED };
        using var accepted = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        var receipt = await accepted.EnsureSuccessStatusCode().Content.ReadAsStringAsync(Cancellation);
        using var scope = own.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var history = await AppMigrationHistory.CaptureAsync(db, Cancellation);
        var previous = db.Database.GetMigrations().TakeWhile(id => !id.EndsWith("_BindDraftReceiptBaseline", StringComparison.Ordinal)).Last();

        var error = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => db.Database.MigrateAsync(previous, Cancellation));

        Assert.Contains("Cannot remove reviewed baseline evidence", error.Message, StringComparison.Ordinal);
        await history.AssertUnchangedAsync(Cancellation);
        using var replay = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        Assert.Equal(receipt, await replay.EnsureSuccessStatusCode().Content.ReadAsStringAsync(Cancellation));
    }

    [Fact]
    public async Task An_unchanged_draft_receipt_binds_the_reviewed_pointer_even_after_an_identical_live_replacement()
    {
        using var editor = await EditorAsync();
        var call = await CreateReceiptCallAsync(editor);
        var body = new { jsonData = PUBLISHED };
        using var accepted = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        var original = await accepted.EnsureSuccessStatusCode().Content.ReadAsStringAsync(Cancellation);
        var observed = editor.DefaultRequestHeaders.GetValues("If-Draft-Baseline").Single();
        var id = FormId(call.Form);
        await PreviouslyPublishedForm.AppendHistoricalAsync(fixture.Factory.Services, id, PUBLISHED);

        using var replay = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        Assert.Equal(original, await replay.EnsureSuccessStatusCode().Content.ReadAsStringAsync(Cancellation));
        var other = call with { Key = Guid.NewGuid() };
        using var stale = await other.SendAsync(HttpMethod.Put, "\"0\"", body);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var problem = await stale.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var winner = problem.GetProperty("draft").GetProperty("baselineToken").GetString();
        Assert.NotEqual(observed, winner);
        editor.DefaultRequestHeaders.Remove("If-Draft-Baseline");
        editor.DefaultRequestHeaders.Add("If-Draft-Baseline", winner);
        using var mismatch = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        Assert.Equal("draft_operation_mismatch", (await mismatch.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("errorCode").GetString());
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(observed, (await db.DraftReceipts.SingleAsync(r => r.FormId == id, Cancellation)).ReviewedBaseline);
        Assert.False(await db.FormDraftOperations.AnyAsync(r => r.FormId == id, Cancellation));
    }

    [Theory]
    [InlineData(EDITED, "saved", 3)]
    [InlineData(PUBLISHED, "unchanged", 2)]
    public async Task Concurrent_draft_receipts_replay_the_original_outcome_after_another_edit(string candidate, string outcome, int historyCount)
    {
        // Arrange
        using var editor = await EditorAsync();
        var operation = await CreateReceiptCallAsync(editor);
        var body = new { jsonData = candidate, operationInput = "[1,2]" };

        // Act
        var replies = await OverlapAtReceiptCommitAsync(operation, body, body);
        using var first = replies[0].EnsureSuccessStatusCode();
        using var second = replies[1].EnsureSuccessStatusCode();
        var tag = first.Headers.ETag!;
        editor.DefaultRequestHeaders.IfMatch.Add(tag);
        using var later = await editor.PutAsJsonAsync($"{operation.Form}/draft", new { jsonData = "{}" }, Cancellation);
        later.EnsureSuccessStatusCode();
        editor.DefaultRequestHeaders.IfMatch.Clear();
        using var recovered = await operation.SendAsync(HttpMethod.Post, "\"0\"", new { body.operationInput });
        using var replayed = await operation.SendAsync(HttpMethod.Put, "\"0\"", body);

        // Assert
        var original = await first.Content.ReadAsStringAsync(Cancellation);
        using var acknowledgement = JsonDocument.Parse(original);
        acknowledgement.RootElement.GetProperty("outcome").GetString().Should().Be(outcome);
        foreach (var reply in new[] { second, recovered, replayed })
        {
            reply.EnsureSuccessStatusCode().Headers.ETag.Should().Be(tag);
            (await reply.Content.ReadAsStringAsync(Cancellation)).Should().Be(original);
        }
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.DraftReceipts.CountAsync(Cancellation)).Should().Be(1);
        (await db.FormDraftOperations.CountAsync(Cancellation)).Should().Be(historyCount);
    }

    [Theory]
    [InlineData(EDITED)]
    [InlineData(PUBLISHED)]
    public async Task A_historical_draft_receipt_without_baseline_provenance_is_recoverable_but_cannot_acknowledge_a_put(string candidate)
    {
        using var editor = await EditorAsync();
        var call = await CreateReceiptCallAsync(editor);
        var body = new { jsonData = candidate };
        using var saved = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        saved.EnsureSuccessStatusCode();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.DraftReceipts.SingleAsync(r => r.Key == call.Key, Cancellation);
        var historical = JsonSerializer.SerializeToNode(receipt.Response)!;
        historical.AsObject().Remove("BaselineToken");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"DraftReceipts\" SET \"ReviewedBaseline\"=NULL, \"Response\"={historical.ToJsonString()} WHERE \"Key\"={call.Key}", Cancellation);

        using var recovered = await call.SendAsync(HttpMethod.Post, "\"0\"", body);
        var original = await recovered.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(receipt.Response.Outcome, original.GetProperty("outcome").GetString());
        Assert.Equal(saved.Headers.ETag, recovered.Headers.ETag);
        Assert.False(original.TryGetProperty("baselineToken", out var token) && token.ValueKind != JsonValueKind.Null);
        using var refused = await call.SendAsync(HttpMethod.Put, "\"0\"", body);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Null(await db.DraftReceipts.Where(r => r.Key == call.Key).Select(r => r.ReviewedBaseline).SingleAsync(Cancellation));
    }

    private async Task<HttpResponseMessage[]> OverlapAtReceiptCommitAsync(ReceiptCall operation, object first, object second)
    {
        var gate = fixture.Factory.Services.GetRequiredService<AppCommandGate>();
        using var committing = gate.PauseAtCommitAfter(DraftReceiptInsert());
        var original = operation.SendAsync(HttpMethod.Put, "\"0\"", first);
        await committing.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        // While the receipt insert is still uncommitted, a different request has begun its
        // transaction, read the form and reached the admission check. Its snapshot predates commit.
        using var reading = gate.PauseInTransactionAt(PendingUpgradeRead());
        var contender = operation.SendAsync(HttpMethod.Put, "\"0\"", second);
        await reading.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        reading.Release();
        committing.Release();
        return await Task.WhenAll(original, contender);
    }

    [Theory]
    [InlineData(PUBLISHED)]
    [InlineData(EDITED)]
    public async Task Overlapping_draft_receipts_with_different_inputs_acknowledge_only_the_first(string candidate)
    {
        using var editor = await EditorAsync();
        var operation = await CreateReceiptCallAsync(editor);
        var replies = await OverlapAtReceiptCommitAsync(operation,
            new { jsonData = candidate, operationInput = "[1,2]" }, new { jsonData = candidate, operationInput = "[2,1]" });
        using var accepted = replies[0].EnsureSuccessStatusCode();
        using var rejected = replies[1];
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var recovered = await operation.SendAsync(HttpMethod.Post, "\"0\"", new { operationInput = "[1,2]" });
        recovered.EnsureSuccessStatusCode().Headers.ETag.Should().Be(accepted.Headers.ETag);
    }

    [Fact]
    public async Task Draft_receipt_mismatches_never_replace_a_winner_or_acknowledge_a_stale_first_attempt()
    {
        using var editor = await EditorAsync();
        var operation = await CreateReceiptCallAsync(editor);
        var body = new { jsonData = EDITED, operationInput = "[1,2]" };
        using var accepted = await operation.SendAsync(HttpMethod.Put, "\"0\"", body);
        accepted.EnsureSuccessStatusCode();

        using var differentBase = await operation.SendAsync(HttpMethod.Post, "\"2\"", new { body.operationInput });
        using var differentInput = await operation.SendAsync(HttpMethod.Put, "\"0\"", new { body.jsonData, operationInput = "[2,1]" });
        using var differentCandidate = await operation.SendAsync(HttpMethod.Put, "\"0\"", new { jsonData = EDITED + " ", body.operationInput });
        var unused = operation with { Key = Guid.NewGuid() };
        using var stale = await unused.SendAsync(HttpMethod.Put, "\"0\"", body);
        using var missing = await unused.SendAsync(HttpMethod.Post, "\"0\"", new { body.operationInput });

        foreach (var refused in new[] { differentBase, differentInput, differentCandidate })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            problem.GetProperty("errorCode").GetString().Should().Be("draft_operation_mismatch");
        }
        stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(PUBLISHED)]
    [InlineData(EDITED)]
    public async Task Failed_draft_receipt_commit_rolls_back_both_the_acknowledgement_and_the_write(string candidate)
    {
        using var editor = await EditorAsync();
        var operation = await CreateReceiptCallAsync(editor);
        using var failure = fixture.Factory.Services.GetRequiredService<AppCommandGate>()
            .PauseAtCommitAfter(DraftReceiptInsert(), new InvalidOperationException("Test receipt commit failure."));
        failure.Release();
        using var rejected = await operation.SendAsync(HttpMethod.Put, "\"0\"", new { jsonData = candidate });
        failure.Reached.IsCompletedSuccessfully.Should().BeTrue();
        rejected.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        using var missing = await operation.SendAsync(HttpMethod.Post, "\"0\"", new { jsonData = candidate });
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var current = await editor.GetAsync($"{operation.Form}/draft", Cancellation);
        current.EnsureSuccessStatusCode().Headers.ETag!.Tag.Should().Be("\"0\"");
    }

    [GeneratedRegex(@"INSERT\s+INTO\s+[\[""]DraftReceipts", RegexOptions.IgnoreCase)]
    private static partial Regex DraftReceiptInsert();

    [Fact]
    public async Task Draft_receipt_lookup_requires_the_same_caller_current_tenant_and_accessible_form()
    {
        var options = IntegrationWorldOptions.MultiTenant with { DefaultPassword = $"Fixture1!{Guid.NewGuid():N}" };
        var world = await fixture.PrepareWorldAsync(options, Cancellation);
        using var owner = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, cancellationToken: Cancellation);
        var operation = await CreateReceiptCallAsync(owner);
        var directInput = new { jsonData = EDITED };
        using var accepted = await operation.SendAsync(HttpMethod.Put, "\"0\"", directInput);
        accepted.EnsureSuccessStatusCode().Headers.ETag!.Tag.Should().Be("\"2\"");
        using var direct = await operation.SendAsync(HttpMethod.Post, "\"0\"", directInput);
        direct.EnsureSuccessStatusCode().Headers.ETag.Should().Be(accepted.Headers.ETag);
        (await direct.Content.ReadAsStringAsync(Cancellation)).Should().Be(await accepted.Content.ReadAsStringAsync(Cancellation));

        foreach (var client in new[] { admin, other })
        {
            using var inaccessible = await (operation with { Client = client }).SendAsync(HttpMethod.Post, "\"0\"", directInput);
            inaccessible.StatusCode.Should().Be(HttpStatusCode.NotFound);
            inaccessible.Headers.ETag.Should().BeNull();
        }
        await AssertRevocationAsync(operation, admin, world.Tenants[0].Creator.Id);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var formId = FormId(operation.Form);
        (await db.DraftReceipts.CountAsync(row => row.FormId == formId, Cancellation)).Should().Be(1);
        (await db.FormDraftOperations.CountAsync(row => row.FormId == formId, Cancellation)).Should().Be(2);
        using var deleted = await admin.DeleteAsync(operation.Form, Cancellation);
        deleted.EnsureSuccessStatusCode();
        using var hidden = await operation.SendAsync(HttpMethod.Post, "\"0\"", directInput);
        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task AssertRevocationAsync(ReceiptCall operation, HttpClient admin, long creatorId)
    {
        var roles = $"/api/users/{creatorId}/roles";
        var directInput = new { jsonData = EDITED };
        using var revoked = await admin.PutAsJsonAsync(roles, new { roleNames = Array.Empty<string>() }, Cancellation);
        revoked.EnsureSuccessStatusCode();
        using var denied = await operation.SendAsync(HttpMethod.Post, "\"0\"", directInput);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        denied.Headers.ETag.Should().BeNull();
        using var restored = await admin.PutAsJsonAsync(roles, new { roleNames = _creatorRoles }, Cancellation);
        restored.EnsureSuccessStatusCode();
        using var visible = await operation.SendAsync(HttpMethod.Post, "\"0\"", directInput);
        visible.EnsureSuccessStatusCode().Headers.ETag!.Tag.Should().Be("\"2\"");
    }
}
