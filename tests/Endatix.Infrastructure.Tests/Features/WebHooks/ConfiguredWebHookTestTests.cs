using System.Net;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class ConfiguredWebHookTestTests
{
    private const string DESTINATION = "https://receiver.example/registered";
    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();
    private string[] _permissions = [Actions.Tenant.ManageSettings];
    private readonly TenantSettings _settings = new(1);

    [Fact]
    public async Task SendAsync_CancelledBeforeSigning_DoesNotConvertCancellationIntoFailure()
    {
        using var receiver = new RegisteredReceiver(HttpStatusCode.OK);
        using var client = new HttpClient(receiver);
        var test = Configured(client, true, DESTINATION);
        var key = WebHookEndpointKey.Of(DESTINATION);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.SendAsync(new("form_created", key), new CancellationToken(true)));
        receiver.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{broken")]
    public async Task SendAsync_InitialSigningLookupFails_ReturnsOnlyScopedFailureAndDoesNotPost(string invalidState)
    {
        using var receiver = new RegisteredReceiver(HttpStatusCode.OK);
        using var client = new HttpClient(receiver);
        var test = Configured(client, true, DESTINATION);
        typeof(TenantSettings).GetProperty(nameof(TenantSettings.WebHookSigningJson))!.SetValue(_settings, invalidState);
        var key = WebHookEndpointKey.Of(DESTINATION);
        var result = await test.SendAsync(new("form_created", key), TestContext.Current.CancellationToken);
        result.Value.Should().Be(new WebHookTestResult("tenant", key, "failed"));
        receiver.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(false, DESTINATION, "disabled")]
    [InlineData(true, "", "empty")]
    [InlineData(true, "https://receiver.example/changed", "refused")]
    public async Task SendAsync_IneligibleDestination_SendsNothing(bool enabled, string url, string outcome)
    {
        // Arrange
        using var receiver = new RegisteredReceiver(HttpStatusCode.OK);
        using var client = new HttpClient(receiver);
        var test = Configured(client, enabled, url);

        // Act
        var result = await test.SendAsync(new("form_created", WebHookEndpointKey.Of(DESTINATION)), TestContext.Current.CancellationToken);

        // Assert
        result.Value.Outcome.Should().Be(outcome);
        receiver.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "delivered")]
    [InlineData(HttpStatusCode.Redirect, "failed")]
    [InlineData(HttpStatusCode.BadGateway, "failed")]
    [InlineData(null, "refused")]
    public async Task SendAsync_EnabledConfiguredDestination_ReportsSingleAttempt(HttpStatusCode? status, string outcome)
    {
        // Arrange
        using var receiver = new RegisteredReceiver(status);
        using var client = new HttpClient(receiver);
        var test = Configured(client, true, DESTINATION);

        // Act
        var result = await test.SendAsync(new("form_created", WebHookEndpointKey.Of(DESTINATION)), TestContext.Current.CancellationToken);

        // Assert
        result.Value.Should().Be(new WebHookTestResult("tenant", WebHookEndpointKey.Of(DESTINATION), outcome));
        receiver.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(true, ResultStatus.Forbidden)]
    [InlineData(false, ResultStatus.NotFound)]
    public async Task SendAsync_FormEditorCannotTestInheritedOrMissingFormDestination(bool exists, ResultStatus status)
    {
        // Arrange
        _permissions = [Actions.Forms.Edit];
        if (exists)
        {
            _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>())
                .Returns(Form.Create(5, new FormCreateArgs(1, "Inherits tenant settings")));
        }
        using var receiver = new RegisteredReceiver(HttpStatusCode.OK);
        using var client = new HttpClient(receiver);
        var test = Configured(client, true, DESTINATION);

        // Act
        var result = await test.SendAsync(new("form_created", WebHookEndpointKey.Of(DESTINATION), 5), TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(status);
        receiver.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(Actions.Access.Hub, "form_created", ResultStatus.Forbidden)]
    [InlineData(Actions.Tenant.ManageSettings, "submission_collection_status_changed", ResultStatus.NotFound)]
    [InlineData(Actions.Tenant.ManageSettings, "form__created", ResultStatus.NotFound)]
    public async Task SendAsync_WithoutPermissionOrShippedEvent_SendsNothing(string permission, string eventName, ResultStatus status)
    {
        // Arrange
        _permissions = [permission];
        using var receiver = new RegisteredReceiver(HttpStatusCode.OK);
        using var client = new HttpClient(receiver);
        var test = Configured(client, true, DESTINATION);

        // Act
        var result = await test.SendAsync(new(eventName, WebHookEndpointKey.Of(DESTINATION)), TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(status);
        receiver.Calls.Should().Be(0);
    }

    private ConfiguredWebHookTest Configured(HttpClient client, bool enabled, string url)
    {
        var authorization = Substitute.For<ICurrentUserAuthorizationService>();
        authorization.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser("1", 1, [], _permissions)));
        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new() { IsEnabled = enabled, WebHookEndpoints = [new() { Url = url }] };
        _settings.UpdateWebHookSettings(config);
        var rows = Substitute.For<IRepository<TenantSettings>>();
        rows.FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>()).Returns(_settings);
        var reader = new WebHookEventConfigReader(_forms, rows, NullLogger<WebHookEventConfigReader>.Instance);
        var sender = new WebHookSampleSender(client, Substitute.For<IIdGenerator<long>>(), NullLoggerFactory.Instance);
        return new(reader, sender, authorization);
    }

    private sealed class RegisteredReceiver(HttpStatusCode? status) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            request.RequestUri!.AbsoluteUri.Should().Be(DESTINATION);
            if (status is null)
            {
                throw new HttpRequestException("Receiver not reachable", new OutboundAddressRefusedException(OutboundAddressRefusalReason.ReservedName));
            }

            return Task.FromResult(new HttpResponseMessage(status.Value) { Content = new StringContent("private receiver contents") });
        }
    }
}
