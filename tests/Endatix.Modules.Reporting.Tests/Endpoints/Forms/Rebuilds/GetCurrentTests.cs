using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Endpoints.Forms.Rebuilds;
using Endatix.Modules.Reporting.Features.Rebuilds;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Reporting.Tests.Endpoints.Forms.Rebuilds;

public sealed class GetCurrentTests
{
    private const long FORM_ID = 100;
    private const long REBUILD_ID = 9;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private readonly ITenantContext _tenantContext = Substitute.For<ITenantContext>();

    public GetCurrentTests()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
    }

    [Fact]
    public void Configure_GetsTheCurrentRoute()
    {
        // Arrange
        var endpoint = GetCurrent();

        // Act
        endpoint.Configure();

        // Assert
        endpoint.Definition.Routes.Should().Equal("forms/{formId}/reporting/rebuilds/current");
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsTheLatestRebuild()
    {
        // Arrange
        var view = StartTests.View(REBUILD_ID);
        _mediator.Send(Arg.Any<GetCurrentRebuildQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success(view));

        // Act
        var response = await GetCurrent().ExecuteAsync(new GetCurrentRebuildRequest { FormId = FORM_ID }, Ct);

        // Assert
        response.Result.Should().BeOfType<Ok<RebuildView>>().Which.Value.Should().Be(view);
        await _mediator.Received(1).Send(new GetCurrentRebuildQuery(SampleData.TENANT_ID, FORM_ID), Ct);
    }

    [Fact]
    public async Task ExecuteAsync_WhenNeverRebuilt_Returns404()
    {
        // Arrange
        _mediator.Send(Arg.Any<GetCurrentRebuildQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result<RebuildView>.NotFound("The form has no reporting rebuild."));

        // Act
        var response = await GetCurrent().ExecuteAsync(new GetCurrentRebuildRequest { FormId = FORM_ID }, Ct);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData(FORM_ID, true)]
    [InlineData(0, false)]
    public void Validator_NeedsTheForm(long formId, bool valid)
    {
        // Act
        var result = new GetCurrentRebuildValidator().Validate(new GetCurrentRebuildRequest { FormId = formId });

        // Assert
        result.IsValid.Should().Be(valid);
    }

    private GetCurrent GetCurrent() => Factory.Create<GetCurrent>(_mediator, _tenantContext);
}
