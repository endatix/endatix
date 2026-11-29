using Endatix.Api.Endpoints.WebHooks;
using FastEndpoints;

namespace Endatix.Api.Tests.Endpoints.WebHooks;

public sealed class WebHookDiscoveryTests
{
    [Fact]
    public async Task ListEvents_PagePastEnd_ReturnsLastPageAndItsSchema()
    {
        // Arrange
        var endpoint = Factory.Create<ListEvents>();
        var request = new WebHookEventsRequest { Page = int.MaxValue, PageSize = 2 };

        // Act
        var response = await endpoint.ExecuteAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var page = response.Value!;
        page.Page.Should().Be(3);
        page.TotalRecords.Should().Be(6);
        page.Items.Select(e => e.EventName).Should().Equal("submission_closed", "submission_completed");
        page.Items.Should().OnlyContain(e => e.Schema.GetProperty("type").GetString() == "object");
    }

    [Fact]
    public void Validate_CataloguePageSizeAboveLimit_IsInvalid()
    {
        // Arrange
        var validator = new WebHookEventsValidator();

        // Act
        var result = validator.Validate(new WebHookEventsRequest { PageSize = int.MaxValue });

        // Assert
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validate_FormTestWithUrlInsteadOfKey_IsInvalid()
    {
        // Arrange
        var request = new FormWebHookTestRequest { EventName = "form_created", DestinationKey = "https://receiver.example", FormId = 1 };

        // Act
        var result = new FormWebHookTestValidator().Validate(request);

        // Assert
        result.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(request.DestinationKey));
    }
}
