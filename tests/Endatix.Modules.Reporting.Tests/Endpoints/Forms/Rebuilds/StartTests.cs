using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Endpoints.Forms.Rebuilds;
using Endatix.Modules.Reporting.Features.Rebuilds;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Reporting.Tests.Endpoints.Forms.Rebuilds;

public sealed class StartTests
{
    private const long FORM_ID = 100;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private readonly IUserContext _userContext = Substitute.For<IUserContext>();
    private readonly ICurrentUserAuthorizationService _authorization = Substitute.For<ICurrentUserAuthorizationService>();
    private readonly Start _endpoint;

    public StartTests()
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        _userContext.GetCurrentUserId().Returns("7");
        _authorization.ValidateAccessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _endpoint = Factory.Create<Start>(_mediator, tenantContext, _userContext, _authorization);
    }

    [Fact]
    public void Configure_PostsToTheFormsRebuildsRoute()
    {
        // Act
        _endpoint.Configure();

        // Assert
        _endpoint.Definition.Routes.Should().Equal("forms/{formId}/reporting/rebuilds");
        _endpoint.Definition.Verbs.Should().Equal(Http.POST.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_WhenStarted_Returns202WithTheRebuildAndDefaultsEveryScope()
    {
        // Arrange
        var view = View();
        _mediator.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new RebuildStarted(view, 200)));

        // Act
        var response = await _endpoint.ExecuteAsync(new StartRebuildRequest { FormId = FORM_ID, Scopes = [] }, Ct);

        // Assert
        response.Result.Should().BeOfType<Accepted<RebuildView>>().Which.Value.Should().Be(view);
        await _mediator.Received(1).Send(
            Arg.Is<StartRebuildCommand>(command =>
                command.TenantId == SampleData.TENANT_ID
                && command.FormId == FORM_ID
                && !command.Replace
                && !command.Force
                && command.Scopes.SequenceEqual(ReportingRebuildScopes.All)
                && command.UserId == 7),
            Ct);
        await _authorization.DidNotReceive().ValidateAccessAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_PassesTheScopesAsked_AndNoUserWhenTheIdIsNotANumber()
    {
        // Arrange
        _userContext.GetCurrentUserId().Returns("service");
        _mediator.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new RebuildStarted(View(), 200)));

        // Act
        await _endpoint.ExecuteAsync(
            new StartRebuildRequest { FormId = FORM_ID, Force = true, Scopes = [ReportingRebuildScopes.Incomplete] },
            Ct);

        // Assert
        await _mediator.Received(1).Send(
            Arg.Is<StartRebuildCommand>(command =>
                command.Force
                && command.Scopes.SequenceEqual(new[] { ReportingRebuildScopes.Incomplete })
                && command.UserId == null),
            Ct);
        await _authorization.Received(1).ValidateAccessAsync(Actions.Forms.Edit, Ct);
    }

    [Fact]
    public async Task ExecuteAsync_WhenAReplaceLacksFormsEdit_ReturnsForbiddenAndStartsNothing()
    {
        // Arrange
        _authorization.ValidateAccessAsync(Actions.Forms.Edit, Arg.Any<CancellationToken>())
            .Returns(Result.Forbidden("forms.edit required"));

        // Act
        var response = await _endpoint.ExecuteAsync(new StartRebuildRequest { FormId = FORM_ID, Replace = true }, Ct);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await _mediator.DidNotReceive().Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_WhenARebuildIsInProgress_Returns409NamingIt()
    {
        // Arrange
        _mediator.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<RebuildStarted>.Conflict(new ExistingResource(RebuildQueries.InProgressCode, "rebuildId", "9"), "busy"));

        // Act
        var response = await _endpoint.ExecuteAsync(new StartRebuildRequest { FormId = FORM_ID }, Ct);

        // Assert
        var problem = response.Result.Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.ProblemDetails.Extensions["rebuildId"].Should().Be("9");
        problem.ProblemDetails.Extensions.Should().NotContainKey("previousSchemaRetained");
    }

    [Fact]
    public async Task ExecuteAsync_WhenAPublishedAliasWouldChangeMeaning_Returns409RetainingThePreviousSchema()
    {
        // Arrange
        _mediator.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<RebuildStarted>.Conflict("alias q1 is taken"));

        // Act
        var response = await _endpoint.ExecuteAsync(new StartRebuildRequest { FormId = FORM_ID, Replace = true }, Ct);

        // Assert
        var problem = response.Result.Should().BeOfType<ProblemHttpResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.ProblemDetails.Detail.Should().Be("alias q1 is taken");
        problem.ProblemDetails.Extensions["previousSchemaRetained"].Should().Be(true);
        problem.ProblemDetails.Extensions["previousExportAvailable"].Should().Be(false);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheFormIsMissing_Returns404()
    {
        // Arrange
        _mediator.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<RebuildStarted>.NotFound("Form not found."));

        // Act
        var response = await _endpoint.ExecuteAsync(new StartRebuildRequest { FormId = FORM_ID }, Ct);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, new[] { "completed" })]
    [InlineData(true, null)]
    [InlineData(true, new[] { "completed", "incomplete" })]
    public void Validator_AcceptsValidScopes(bool replace, string[]? scopes)
    {
        // Act
        var result = new StartRebuildValidator().Validate(
            new StartRebuildRequest { FormId = FORM_ID, Replace = replace, Scopes = scopes?.ToList() });

        // Assert
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, false, null)]
    [InlineData(FORM_ID, false, new[] { "done" })]
    [InlineData(FORM_ID, false, new[] { "completed", "completed" })]
    [InlineData(FORM_ID, true, new[] { "incomplete" })]
    public void Validator_RefusesBadInput(long formId, bool replace, string[]? scopes)
    {
        // Act
        var result = new StartRebuildValidator().Validate(
            new StartRebuildRequest { FormId = formId, Replace = replace, Scopes = scopes?.ToList() });

        // Assert
        result.IsValid.Should().BeFalse();
    }

    internal static RebuildView View(long rebuildId = 9) =>
        new(
            rebuildId,
            FORM_ID,
            new RebuildModeView(false, false, ReportingRebuildScopes.All),
            ReportingRebuildStatus.Queued,
            null,
            new RebuildProgressView(ReportingRebuildScopes.Completed, 0, 0, 0),
            [],
            null,
            false,
            DateTime.UtcNow,
            null,
            null);
}
