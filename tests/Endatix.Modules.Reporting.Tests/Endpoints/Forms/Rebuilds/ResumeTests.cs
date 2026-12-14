using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Endpoints.Forms.Rebuilds;
using Endatix.Modules.Reporting.Features.Rebuilds;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Reporting.Tests.Endpoints.Forms.Rebuilds;

public sealed class ResumeTests
{
    private const long FORM_ID = 100;
    private const long REBUILD_ID = 9;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private readonly ITenantContext _tenantContext = Substitute.For<ITenantContext>();
    private readonly ICurrentUserAuthorizationService _authorization = Substitute.For<ICurrentUserAuthorizationService>();

    public ResumeTests()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
    }

    [Fact]
    public void Configure_PostsToTheResumeRoute()
    {
        // Arrange
        var endpoint = Resume();

        // Act
        endpoint.Configure();

        // Assert
        endpoint.Definition.Routes.Should().Equal("forms/{formId}/reporting/rebuilds/{rebuildId}/resume");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_PassesWhetherTheCallerMayEditTheForm_AndReturns202(bool mayEdit)
    {
        // Arrange
        _authorization.ValidateAccessAsync(Actions.Forms.Edit, Arg.Any<CancellationToken>())
            .Returns(mayEdit ? Result.Success() : Result.Forbidden("no"));
        var view = StartTests.View(REBUILD_ID);
        _mediator.Send(Arg.Any<ResumeRebuildCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success(view));

        // Act
        var response = await Resume().ExecuteAsync(new ResumeRebuildRequest { FormId = FORM_ID, RebuildId = REBUILD_ID }, Ct);

        // Assert
        response.Result.Should().BeOfType<Accepted<RebuildView>>().Which.Value.Should().Be(view);
        await _mediator.Received(1).Send(
            new ResumeRebuildCommand(SampleData.TENANT_ID, FORM_ID, REBUILD_ID, mayEdit),
            Ct);
    }

    [Fact]
    public async Task ExecuteAsync_WhenRefused_ReturnsTheProblem()
    {
        // Arrange
        _authorization.ValidateAccessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _mediator.Send(Arg.Any<ResumeRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<RebuildView>.Conflict("not stopped"));

        // Act
        var response = await Resume().ExecuteAsync(new ResumeRebuildRequest { FormId = FORM_ID, RebuildId = REBUILD_ID }, Ct);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Theory]
    [InlineData(FORM_ID, REBUILD_ID, true)]
    [InlineData(0, REBUILD_ID, false)]
    [InlineData(FORM_ID, 0, false)]
    public void Validator_NeedsBothIds(long formId, long rebuildId, bool valid)
    {
        // Act
        var result = new ResumeRebuildValidator().Validate(new ResumeRebuildRequest { FormId = formId, RebuildId = rebuildId });

        // Assert
        result.IsValid.Should().Be(valid);
    }

    private Resume Resume() => Factory.Create<Resume>(_mediator, _tenantContext, _authorization);
}
