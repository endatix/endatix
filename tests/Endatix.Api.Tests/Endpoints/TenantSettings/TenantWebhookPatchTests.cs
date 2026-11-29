using Endatix.Api.Endpoints.TenantSettings;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.TenantSettings;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using Endatix.Infrastructure.Features.WebHooks;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.TenantSettings;

public sealed class TenantWebhookPatchTests
{
    [Fact]
    public async Task ExecuteAsync_Replacement_PassesConfigurationAndReturnsManagerDestinationKey()
    {
        // Arrange
        const string url = "https://receiver.example/registered";
        var request = new PartialUpdateTenantSettingsRequest { WebHookSettings = new WebHookConfiguration() };
        request.WebHookSettings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url }] };
        var dto = new TenantSettingsDto { TenantId = 81, WebHookSettings = new WebHookConfigurationDto() };
        dto.WebHookSettings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url }] };
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Is<PartialUpdateTenantSettingsCommand>(r => r.WebHookSettings == request.WebHookSettings),
            Arg.Any<CancellationToken>()).Returns(Result.Success(dto));
        var endpoint = Factory.Create<PartialUpdate>(mediator);

        // Act
        var response = await endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var model = response.Result.Should().BeOfType<Ok<TenantSettingsModel>>().Subject.Value!;
        var destination = model.WebHookSettings!.Events["FormCreated"].WebHookEndpoints.Should().ContainSingle().Subject;
        destination.Url.Should().Be(url);
        destination.DestinationKey.Should().Be(WebHookEndpointKey.Of(url));
        endpoint.HttpContext.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
    }

    [Fact]
    public void Validate_EmptyEventsMapAlone_IsAValidReplacement()
    {
        // Arrange
        var request = new PartialUpdateTenantSettingsRequest { WebHookSettings = new() };

        // Act
        var result = new PartialUpdateTenantSettingsValidator().Validate(request);

        // Assert
        result.IsValid.Should().BeTrue();
    }
}
