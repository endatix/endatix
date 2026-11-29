using System.Net;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.BackgroundJobs;

public sealed partial class WebHookDeliveryJobHandlerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LegacyFormClearedBeforeMigrationIsIndistinguishableFromTenantInheritance(bool originallyFormOwned)
    {
        var tenant = new TenantSettings(TenantId, webHookSettingsJson: ConfigJson(EndpointUrl));
        var original = Form.Create(12, new FormCreateArgs(TenantId, "fixture",
            WebHookSettingsJson: originallyFormOwned ? ConfigJson(EndpointUrl) : null));
        var owner = originallyFormOwned ? original.WebHookSettings : tenant.WebHookSettings;
        var url = owner.Events["SubmissionCompleted"].WebHookEndpoints.Single().Url;
        var messageId = await SeedMessageAsync(TenantId);
        var job = new BackgroundJobContext(1, WebHookDeliveryPayload.JobType, TenantId,
            JsonSerializer.Serialize(new { outboxMessageId = messageId, endpointKey = WebHookEndpointKey.Of(url) }), 1);

        // Old writers left no tombstone: both histories load this same form, with an empty migration ledger.
        var current = Form.Create(12, new FormCreateArgs(TenantId, "fixture"));
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>()).Returns(current);
        var result = await CreateHandler().ExecuteAsync(job, Ct);

        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should().Contain("original destination");
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_LegacyRetryWithNoDurableBinding_RefusesWithoutPosting()
    {
        var messageId = await SeedMessageAsync(TenantId);
        var job = UnboundJob(messageId, WebHookEndpointKey.Of(EndpointUrl)) with { AttemptCount = 2 };

        var result = await CreateHandler().ExecuteAsync(job, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SeparateWorkerRetryCannotFollowReplacementOrInheritedOwner(bool inherit)
    {
        var form = Form.Create(12, new FormCreateArgs(TenantId, "fixture", WebHookSettingsJson: ConfigJson(EndpointUrl)));
        form.UpdateWebHookSigning(WebHookEndpointKey.Of(EndpointUrl), "synthetic-protected", DateTimeOffset.UnixEpoch);
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>()).Returns(form);
        var messageId = await SeedMessageAsync(TenantId);
        var job = Job(messageId, WebHookEndpointKey.Of(EndpointUrl), ownerFormId: form.Id);
        var ct = TestContext.Current.CancellationToken;
        _http.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<WebHookDeliveryFailedException>(() => CreateHandler().ExecuteAsync(job, ct));
        form.UpdateWebHookSettings(null);
        if (!inherit)
        {
            form.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(ConfigJson(EndpointUrl)));
        }

        var retry = await CreateHandler().ExecuteAsync(job with { AttemptCount = 2 }, ct);
        retry.Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_BoundRetryOnAnotherWorkerDeliversToTheSameUnsignedEndpoint()
    {
        var job = Job(await SeedMessageAsync(TenantId), WebHookEndpointKey.Of(EndpointUrl));
        _http.Status = HttpStatusCode.BadGateway;
        await Assert.ThrowsAsync<WebHookDeliveryFailedException>(() => CreateHandler().ExecuteAsync(job, Ct));
        _http.Status = HttpStatusCode.Accepted;

        var retry = await CreateHandler().ExecuteAsync(job with { AttemptCount = 2 }, Ct);

        retry.IsSuccess.Should().BeTrue();
        _http.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LegacyFirstAttemptCannotAdoptChangedOwnerOrRecreatedDestination(bool inherit)
    {
        var form = Form.Create(12, new FormCreateArgs(TenantId, "fixture", WebHookSettingsJson: ConfigJson(EndpointUrl)));
        form.UpdateWebHookSettings(null);
        if (!inherit)
        {
            form.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(ConfigJson(EndpointUrl)));
        }
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>()).Returns(form);
        var job = UnboundJob(await SeedMessageAsync(TenantId), WebHookEndpointKey.Of(EndpointUrl));

        (await CreateHandler().ExecuteAsync(job, Ct)).Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_NewlyExpandedUnsignedTenantDestinationCarriesItsBindingIntoARetry()
    {
        var messageId = await SeedMessageAsync(TenantId);
        var reader = new WebHookEventConfigReader(_forms, _tenantSettings, NullLogger<WebHookEventConfigReader>.Instance);
        var subscribers = await new WebHookEndpointExpander(reader).ExpandAsync(new OutboxMessageView(_messages.Single()), TenantId, Ct);
        var payload = subscribers.Single().Payload;
        var job = new BackgroundJobContext(1, WebHookDeliveryPayload.JobType, TenantId, BackgroundJobPayloadSerializer.Serialize(payload), 2);

        payload.OutboxMessageId.Should().Be(messageId);
        payload.HasOwner.Should().BeTrue();
        payload.OwnerFormId.Should().BeNull();
        payload.Generation.Should().Be(Guid.Empty);
        (await CreateHandler().ExecuteAsync(job, Ct)).IsSuccess.Should().BeTrue();
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_MissingOwnerIsNotAnExplicitTenantBinding()
    {
        var messageId = await SeedMessageAsync(TenantId);
        var key = WebHookEndpointKey.Of(EndpointUrl);
        var job = Job(messageId, key) with
        {
            PayloadJson = JsonSerializer.Serialize(new { outboxMessageId = messageId, endpointKey = key, generation = Guid.Empty })
        };

        (await CreateHandler().ExecuteAsync(job, Ct)).Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().BeEmpty();
        var roundTrip = () => BackgroundJobPayloadSerializer.Serialize(BackgroundJobPayloadSerializer.Deserialize<WebHookDeliveryPayload>(job.PayloadJson));
        roundTrip.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task ExecuteAsync_ConcurrentWorkersOnlyPostToTheOwnerNamedAtEnqueue()
    {
        var job = Job(await SeedMessageAsync(TenantId), WebHookEndpointKey.Of(EndpointUrl), ownerFormId: 12);
        var resume = new TaskCompletionSource<Form?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var form = Form.Create(12, new FormCreateArgs(TenantId, "form-owned", WebHookSettingsJson: ConfigJson(EndpointUrl)));
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>())
            .Returns(resume.Task, Task.FromResult<Form?>(form));
        var tenantAttempt = CreateHandler().ExecuteAsync(job, Ct);
        tenantAttempt.IsCompleted.Should().BeFalse();
        _http.Requests.Should().BeEmpty();
        try
        {
            (await CreateHandler().ExecuteAsync(job, Ct)).IsSuccess.Should().BeTrue();
        }
        finally
        {
            resume.SetResult(Form.Create(12, new FormCreateArgs(TenantId, "inheriting")));
        }

        (await tenantAttempt).Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().ContainSingle();
    }
}
