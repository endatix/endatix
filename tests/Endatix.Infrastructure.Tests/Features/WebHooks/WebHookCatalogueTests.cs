using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Json.Schema;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class WebHookCatalogueTests
{
    [Fact]
    public async Task SendAsync_StoredCompletionFromReleasedProducer_ValidatesWithoutChangingPayload()
    {
        // Arrange: captured using v0.9.0's SubmissionCompletedEvent and OutboxIntegrationEventDispatcher.
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "completion-v0.9.0.json");
        var payload = (await File.ReadAllTextAsync(fixture, TestContext.Current.CancellationToken)).TrimEnd();
        var row = new OutboxMessage("submission.completed", payload, 11, DateTime.UnixEpoch, 1);

        // Act
        var delivered = await DeliverAsync(row);

        // Assert
        delivered.GetProperty("payload").GetRawText().Should().Be(payload);
        var schema = JsonSchema.FromText(WebHookCatalogue.Events.Single(e => e.EventName == "submission_completed").Schema.GetRawText());
        schema.Evaluate(delivered).IsValid.Should().BeTrue();
        var incomplete = JsonNode.Parse(delivered.GetRawText())!;
        incomplete["payload"]!.AsObject().Remove("jsonData");
        schema.Evaluate(JsonSerializer.SerializeToElement(incomplete)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Events_EveryExample_ValidatesAgainstItsOwnSchema()
    {
        // Arrange
        var events = WebHookCatalogue.Events;

        // Act and assert
        events.Should().HaveCount(6);
        foreach (var entry in events)
        {
            var schema = JsonSchema.FromText(entry.Schema.GetRawText());
            schema.Evaluate(entry.Sample).IsValid.Should().BeTrue(entry.EventName);
        }
    }

    [Theory]
    [InlineData(false, "submission_closed")]
    [InlineData(true, "submission_completed")]
    public async Task SendAsync_CapturedSubmission_ReceiverValidatesAgainstPublishedSchema(bool complete, string eventName)
    {
        // Arrange
        var submission = Submission.Create(123, new SubmissionCreateArgs(74, 69, 22, """{"rating":7}""", false));
        if (complete)
        {
            submission.Update("""{"rating":8}""", 22, 69, isComplete: true);
        }
        else
        {
            submission.ScreenOut();
        }

        var row = new OutboxIntegrationEventDispatcher().Capture([submission])[^1];
        // Act
        var delivered = await DeliverAsync(row);

        // Assert
        var schema = JsonSchema.FromText(WebHookCatalogue.Events.Single(e => e.EventName == eventName).Schema.GetRawText());
        schema.Evaluate(delivered).IsValid.Should().BeTrue();
        delivered.GetProperty("id").GetString().Should().Be("987");
        delivered.GetProperty("payload").TryGetProperty("jsonData", out _).Should().Be(complete);
        schema.Evaluate(JsonSerializer.Deserialize<JsonElement>("{}")).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task SendAsync_CapturedFormEvents_FourSchemasMatchIndependentDeliveries()
    {
        // Arrange
        var form = Form.Create(91, new FormCreateArgs(85, "Original", FolderId: 73));
        form.RaiseCreated();
        form.SetEnabled(true);
        form.UpdateDetails("Changed", null, true, false, null);
        form.Delete();
        var rows = new OutboxIntegrationEventDispatcher().Capture([form]);
        rows.Should().HaveCount(4);

        // Act and assert
        foreach (var row in rows)
        {
            var delivered = await DeliverAsync(row);
            var name = delivered.GetProperty("eventName").GetString();
            var schema = JsonSchema.FromText(WebHookCatalogue.Events.Single(e => e.EventName == name).Schema.GetRawText());
            schema.Evaluate(delivered).IsValid.Should().BeTrue(name);
            delivered.GetProperty("payload").GetProperty("folderId").GetString().Should().Be("73");
            var wrongType = JsonNode.Parse(delivered.GetRawText())!;
            wrongType["payload"]!["folderId"] = 73;
            schema.Evaluate(JsonSerializer.SerializeToElement(wrongType)).IsValid.Should().BeFalse(name);
        }
    }

    private static async Task<JsonElement> DeliverAsync(OutboxMessage row)
    {
        WebHookEvents.TryGetOperation(row.EventType, out var operation).Should().BeTrue();
        using var receiver = new CaptureBody();
        using var client = new HttpClient(receiver);
        var server = new WebHookServer(client, NullLogger<WebHookServer>.Instance);
        var message = new WebHookMessage<JsonElement>(987, operation, JsonSerializer.Deserialize<JsonElement>(row.Payload));
        await server.SendAsync(message, new TaskInstructions("https://receiver.invalid"), TestContext.Current.CancellationToken);
        return receiver.Body;
    }

    private sealed class CaptureBody : HttpMessageHandler
    {
        public JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
