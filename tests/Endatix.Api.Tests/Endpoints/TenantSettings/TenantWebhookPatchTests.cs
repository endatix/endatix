using System.Text.Json;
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
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"evnets":{}}""")]
    [InlineData("""{"events":{},"Events":{}}""")]
    public void Deserialize_ReplacementWithoutOneExplicitMap_RejectsMixedPatch(string replacement)
    {
        // Arrange
        var json = $$"""{"requireFolderAssignment":true,"webHookSettings":{{replacement}}}""";

        // Act
        var read = () => JsonSerializer.Deserialize<PartialUpdateTenantSettingsRequest>(json, JsonSerializerOptions.Web);

        // Assert
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task ExecuteAsync_Replacement_PassesConfigurationAndReturnsManagerDestinationKey()
    {
        // Arrange
        const string url = "https://receiver.example/registered";
        var request = new PartialUpdateTenantSettingsRequest { WebHookSettings = new WebHookConfiguration() };
        var auth = new WebHookAuthConfig { Type = "ApiKey", ApiKeyHeader = "X-Example", ApiKey = "fixture ASCII +/=~" };
        request.WebHookSettings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url, Authentication = auth }] };
        var dto = new TenantSettingsDto { TenantId = 81, WebHookSettings = new WebHookConfigurationDto() };
        dto.WebHookSettings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url }] };
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<PartialUpdateTenantSettingsCommand>(),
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
    public async Task ExecuteAsync_NonAsciiKey_RejectsMixedPatchBeforeDispatchWithoutEchoingCredentials()
    {
        // Arrange
        const string value = "fixture-snowman-\u2603";
        var auth = new WebHookAuthConfig { Type = "ApiKey", ApiKeyHeader = "X-Example", ApiKey = value };
        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new() { WebHookEndpoints = [new() { Url = "https://receiver.example/replacement", Authentication = auth }] };
        var request = new PartialUpdateTenantSettingsRequest { WebHookSettings = config, RequireFolderAssignment = true };
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<PartialUpdateTenantSettingsCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new TenantSettingsDto { TenantId = 81 }));

        // Act
        var result = await Factory.Create<PartialUpdate>(mediator).ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var problem = result.Result.Should().BeOfType<ProblemHttpResult>().Which;
        problem.StatusCode.Should().Be(400);
        problem.ProblemDetails.Detail.Should().NotContain("fixture-snowman").And.NotContain("receiver.example");
        await mediator.DidNotReceive().Send(Arg.Any<PartialUpdateTenantSettingsCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_InvalidReplacement_DoesNotDispatchOtherFields()
    {
        // Arrange
        var config = new WebHookConfiguration();
        config.Events["FormCreated"] = new() { WebHookEndpoints = [new() { Url = "http://localhost" }] };
        var request = new PartialUpdateTenantSettingsRequest { WebHookSettings = config, RequireFolderAssignment = true };
        var mediator = Substitute.For<IMediator>();
        var endpoint = Factory.Create<PartialUpdate>(mediator);

        // Act
        var response = await endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(400);
        await mediator.DidNotReceive().Send(Arg.Any<PartialUpdateTenantSettingsCommand>(), Arg.Any<CancellationToken>());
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
