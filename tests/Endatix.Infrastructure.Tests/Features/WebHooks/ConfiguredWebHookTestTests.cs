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

    private static ConfiguredWebHookTest Configured(HttpClient client, bool enabled, string url)
    {
        var authorization = Substitute.For<ICurrentUserAuthorizationService>();
        authorization.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser("1", 1, [], [Actions.Tenant.ManageSettings])));
        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new() { IsEnabled = enabled, WebHookEndpoints = [new() { Url = url }] };
        var settings = new TenantSettings(1);
        settings.UpdateWebHookSettings(config);
        var rows = Substitute.For<IRepository<TenantSettings>>();
        rows.FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>()).Returns(settings);
        var reader = new WebHookEventConfigReader(Substitute.For<IRepository<Form>>(), rows, NullLogger<WebHookEventConfigReader>.Instance);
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
