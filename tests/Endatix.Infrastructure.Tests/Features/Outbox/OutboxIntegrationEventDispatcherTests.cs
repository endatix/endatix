using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Identity.Authentication;
using FluentAssertions;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public class OutboxIntegrationEventDispatcherTests
{
    private readonly OutboxIntegrationEventDispatcher _sut = new();

    [Fact]
    public void Capture_WithIntegrationEvent_BuildsOutboxMessageFromTheEvent()
    {
        // Arrange
        var aggregate = new TestAggregate(tenantId: 42);
        aggregate.RaiseIntegrationEvent(formId: 123, name: "Survey");

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert
        messages.Should().ContainSingle();
        var message = messages[0];
        message.EventType.Should().Be("test.created");
        message.SchemaVersion.Should().Be(2);
        message.TenantId.Should().Be(42, "a tenant-owned aggregate supplies the authoritative tenant");
        message.Status.Should().Be(OutboxMessageStatus.Pending);
        message.Attempts.Should().Be(0);
        // Long IDs are serialized as strings on the wire (LongToStringConverter), byte-compatible with webhooks.
        message.Payload.Should().Contain("\"formId\":\"123\"").And.Contain("\"name\":\"Survey\"");
    }

    [Fact]
    public void Capture_WhenSourceIsNotTenantOwned_UsesDefaultTenantId()
    {
        // Arrange — a non-tenant-owned (global) aggregate's event is app-level
        var aggregate = new NonTenantAggregate();
        aggregate.RaiseIntegrationEvent(formId: 1, name: "x");

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert
        messages.Should().ContainSingle();
        messages[0].TenantId.Should().Be(AuthConstants.DEFAULT_TENANT_ID);
    }

    [Fact]
    public void Capture_WhenTheEventNamesItsTenant_UsesItOverTheDefaultTenantId()
    {
        // Arrange
        var aggregate = new NonTenantAggregate();
        aggregate.RaiseTenantScopedEvent(tenantId: 42);

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert
        messages.Should().ContainSingle().Which.TenantId.Should().Be(42);
    }

    [Fact]
    public void Capture_WhenTheAggregateIsTenantOwned_UsesItsTenantOverTheEventTenant()
    {
        // Arrange
        var aggregate = new TestAggregate(tenantId: 42);
        aggregate.RaiseTenantScopedEvent(tenantId: 7);

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert
        messages.Should().ContainSingle().Which.TenantId.Should().Be(42, "a tenant-owned aggregate's tenant is authoritative");
    }

    [Fact]
    public void Capture_IgnoresPlainDomainEventsThatAreNotIntegrationEvents()
    {
        // Arrange
        var aggregate = new TestAggregate(tenantId: 42);
        aggregate.RaisePlainDomainEvent();

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert
        messages.Should().BeEmpty();
    }

    [Fact]
    public void Capture_ClearsTheEntityDomainEventsAfterCapturing()
    {
        // Arrange
        var aggregate = new TestAggregate(tenantId: 42);
        aggregate.RaiseIntegrationEvent(formId: 1, name: "x");

        // Act
        _sut.Capture([aggregate]);

        // Assert
        aggregate.DomainEvents.Should().BeEmpty("captured events must not be re-processed");
    }

    [Fact]
    public void Capture_RemovesOnlyTheCapturedIntegrationEvents_AndKeepsPlainDomainEvents()
    {
        // Arrange
        var aggregate = new TestAggregate(tenantId: 42);
        aggregate.RaiseIntegrationEvent(formId: 1, name: "x");
        aggregate.RaisePlainDomainEvent();

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert — only the integration event is captured and removed; the plain one stays in-process
        messages.Should().ContainSingle();
        aggregate.DomainEvents.Should().ContainSingle()
            .Which.Should().BeOfType<PlainDomainEvent>();
    }

    [Fact]
    public void Capture_WithMultipleEventsAcrossEntities_BuildsOneMessagePerIntegrationEvent()
    {
        // Arrange
        var first = new TestAggregate(tenantId: 1);
        first.RaiseIntegrationEvent(formId: 1, name: "a");
        first.RaiseIntegrationEvent(formId: 2, name: "b");
        var second = new TestAggregate(tenantId: 2);
        second.RaiseIntegrationEvent(formId: 3, name: "c");

        // Act
        var messages = _sut.Capture([first, second]);

        // Assert
        messages.Should().HaveCount(3);
        messages.Select(m => m.TenantId).Should().Equal(1, 1, 2);
    }

    [Fact]
    public void Capture_IncludesReportingLifecycleEvents_with_expected_event_types()
    {
        var form = Form.Create(new FormCreateArgs(TenantId: 7, Name: "f"));
        form.Id = 10;
        var formDefinition = new FormDefinition(tenantId: 7, isDraft: false, jsonData: """{"pages":[]}""") { Id = 99 };
        form.AddFormDefinition(formDefinition);
        form.ClearDomainEvents();
        form.UpdateActiveDefinitionSchema("""{"pages":[{"name":"p1"}]}""");

        var submission = Submission.Create(new SubmissionCreateArgs(
            TenantId: 7,
            FormId: 10,
            FormDefinitionId: 99,
            JsonData: "{}",
            IsComplete: true));
        submission.ClearDomainEvents();
        submission.Update("""{"x":1}""", 99, formDefinitionFormId: 10, isComplete: true);
        submission.Delete();

        var messages = _sut.Capture([form, submission]);

        messages.Select(m => m.EventType).Should().BeEquivalentTo(
        [
            "form.definition.updated",
            "submission.updated",
            "submission.deleted",
        ]);
    }

    [Fact]
    public void Capture_SubmissionEvents_StoreIsTestSubmissionAsABooleanBesideTheExistingFields()
    {
        // Arrange
        var submission = Submission.Create(new SubmissionCreateArgs(
            TenantId: 7,
            FormId: 10,
            FormDefinitionId: 99,
            JsonData: "{}",
            IsComplete: true,
            IsTestSubmission: true));
        submission.Id = 501;
        submission.Delete();

        // Act
        var messages = _sut.Capture([submission]);

        // Assert
        messages.Select(m => m.EventType).Should().Equal("submission.created", "submission.completed", "submission.deleted");
        messages.Should().OnlyContain(m =>
            m.Payload.Contains("\"isTestSubmission\":true")
            && m.Payload.Contains("\"submissionId\":\"501\"")
            && m.Payload.Contains("\"formId\":\"10\"")
            && m.Payload.Contains("\"tenantId\":\"7\""));
    }

    [Fact]
    public void Capture_WhenACompletedSubmissionChanges_StoresTheMessageBodyConsumersAgreedOn()
    {
        // Arrange
        var submission = CompletedSubmission();
        submission.Update("""{"a":2}""", 99, formDefinitionFormId: 10, isComplete: true, metadata: """{"source":"import"}""");

        // Act
        var messages = _sut.Capture([submission]);

        // Assert
        messages.Should().ContainSingle().Which.MessageBody
            .Should().Be("""{"formId":"10","submissionId":"501","changes":["answers","metadata"]}""");
    }

    [Fact]
    public void Capture_WhenTheSubmissionHoldsPersonalData_KeepsItOutOfTheMessageBody()
    {
        // Arrange
        string[] personal = ["Ada Lovelace", "ada@example.com", "77001", "vip-panel"];
        var submission = CompletedSubmission();
        submission.SetSubmitter(77001, "ada@example.com", """{"name":"Ada Lovelace"}""");
        submission.Update(
            """{"name":"Ada Lovelace"}""", 99, formDefinitionFormId: 10, isComplete: true, metadata: """{"segment":"vip-panel"}""");

        // Act
        var messages = _sut.Capture([submission]);

        // Assert
        messages.Should().HaveCount(2);
        messages[^1].Payload.Should().ContainAll(personal);
        messages.Should().OnlyContain(message =>
            message.MessageBody != null && !personal.Any(value => message.MessageBody.Contains(value)));
    }

    [Fact]
    public void Capture_WhenTheEventHasNoMessageFormat_StoresNoMessageBody()
    {
        // Arrange
        var aggregate = new TestAggregate(tenantId: 42);
        aggregate.RaiseIntegrationEvent(formId: 123, name: "Survey");

        // Act
        var messages = _sut.Capture([aggregate]);

        // Assert
        messages.Should().ContainSingle().Which.MessageBody.Should().BeNull();
    }

    private static Submission CompletedSubmission()
    {
        var submission = Submission.Create(new SubmissionCreateArgs(
            TenantId: 7,
            FormId: 10,
            FormDefinitionId: 99,
            JsonData: """{"a":1}""",
            IsComplete: true));
        submission.Id = 501;
        submission.ClearDomainEvents();
        return submission;
    }

    private sealed record TestPayload(long FormId, string Name);

    private sealed class TestIntegrationEvent(long formId, string name) : DomainEventBase, IIntegrationEvent
    {
        private readonly TestPayload _payload = new(formId, name);
        public string EventType => "test.created";
        public int SchemaVersion => 2;
        public object GetPayload() => _payload;
    }

    private sealed class TestTenantScopedEvent(long tenantId) : DomainEventBase, ITenantScopedEvent
    {
        public long TenantId => tenantId;
        public string EventType => "test.scoped";
        public object GetPayload() => new { tenantId };
    }

    private sealed class PlainDomainEvent : DomainEventBase;

    private sealed class TestAggregate(long tenantId) : TenantEntity(tenantId)
    {
        public void RaiseIntegrationEvent(long formId, string name)
            => RegisterDomainEvent(new TestIntegrationEvent(formId, name));

        public void RaisePlainDomainEvent() => RegisterDomainEvent(new PlainDomainEvent());

        public void RaiseTenantScopedEvent(long tenantId) => RegisterDomainEvent(new TestTenantScopedEvent(tenantId));
    }

    private sealed class NonTenantAggregate : BaseEntity
    {
        public void RaiseIntegrationEvent(long formId, string name)
            => RegisterDomainEvent(new TestIntegrationEvent(formId, name));

        public void RaiseTenantScopedEvent(long tenantId) => RegisterDomainEvent(new TestTenantScopedEvent(tenantId));
    }
}
