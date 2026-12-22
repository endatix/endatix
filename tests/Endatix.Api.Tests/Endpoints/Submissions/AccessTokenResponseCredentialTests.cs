using Endatix.Api.Endpoints.Submissions;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Abstractions.Submitters;
using Endatix.Core.Entities;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Submissions.Create;
using Endatix.Core.UseCases.Submissions.GetByAccessToken;
using Endatix.Core.UseCases.Submissions.GetByToken;
using Endatix.Core.UseCases.Submissions.Open;
using Endatix.Core.UseCases.Submissions.PartialUpdateByAccessToken;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Tests.Endpoints.Submissions;

/// <summary>An access token's response never carries the submission's own token.</summary>
public class AccessTokenResponseCredentialTests
{
    private readonly IMediator _mediator = Substitute.For<IMediator>();

    [Fact]
    public async Task GetByAccessToken_SubmissionHasToken_ResponseOmitsIt()
    {
        var submission = SubmissionWithToken();
        _mediator.Send(Arg.Any<GetByAccessTokenQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success(submission));
        var endpoint = Factory.Create<GetByAccessToken>(_mediator, Substitute.For<IReCaptchaPolicyService>());

        var response = await endpoint.ExecuteAsync(
            new GetByAccessTokenRequest { FormId = 123, Token = "1.2.v.sig" }, TestContext.Current.CancellationToken);

        ((Ok<SubmissionDetailsModel>)response.Result).Value!.Token.Should().BeNull();
    }

    [Fact]
    public async Task PartialUpdateByAccessToken_SubmissionHasToken_ResponseOmitsIt()
    {
        var submission = SubmissionWithToken();
        _mediator.Send(Arg.Any<PartialUpdateByAccessTokenCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success(submission));
        var endpoint = Factory.Create<PartialUpdateByAccessToken>(_mediator);

        var response = await endpoint.ExecuteAsync(
            new PartialUpdateByAccessTokenRequest { FormId = 123, Token = "1.2.w.sig", JsonData = "{}" },
            TestContext.Current.CancellationToken);

        ((Ok<PartialUpdateSubmissionByTokenResponse>)response.Result).Value!.Token.Should().BeNull();
    }

    [Fact]
    public async Task Open_AccessToken_ResponseOmitsToken()
    {
        _mediator.Send(Arg.Any<OpenSubmissionCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success(SubmissionWithToken()));
        var endpoint = Factory.Create<Open>(_mediator);

        var response = await endpoint.ExecuteAsync(
            new OpenSubmissionRequest { FormId = 123, AccessToken = "1.2.s.sig" }, TestContext.Current.CancellationToken);

        ((Ok<SubmissionModel>)response.Result).Value!.Token.Should().BeNull();
    }

    [Fact]
    public async Task Open_NoAccessToken_ResponseCarriesToken()
    {
        _mediator.Send(Arg.Any<OpenSubmissionCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success(SubmissionWithToken()));
        var endpoint = Factory.Create<Open>(_mediator);

        var response = await endpoint.ExecuteAsync(
            new OpenSubmissionRequest { FormId = 123, SubmissionToken = "t" }, TestContext.Current.CancellationToken);

        ((Ok<SubmissionModel>)response.Result).Value!.Token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Open_CreatedWithoutAccessToken_ResponseCarriesToken()
    {
        _mediator.Send(Arg.Any<OpenSubmissionCommand>(), Arg.Any<CancellationToken>()).Returns(Result<Submission>.Created(SubmissionWithToken()));
        var endpoint = Factory.Create<Open>(_mediator);

        var response = await endpoint.ExecuteAsync(
            new OpenSubmissionRequest { FormId = 123 }, TestContext.Current.CancellationToken);

        ((Created<SubmissionModel>)response.Result).Value!.Token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Create_SubmissionHasToken_ResponseCarriesToken()
    {
        _mediator.Send(Arg.Any<CreateSubmissionCommand>(), Arg.Any<CancellationToken>()).Returns(Result<Submission>.Created(SubmissionWithToken()));
        var endpoint = Factory.Create<Create>(_mediator);

        var response = await endpoint.ExecuteAsync(
            new CreateSubmissionRequest { FormId = 123, JsonData = "{}" }, TestContext.Current.CancellationToken);

        ((Created<SubmissionModel>)response.Result).Value!.Token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CreateOnBehalf_SubmissionHasToken_ResponseCarriesToken()
    {
        _mediator.Send(Arg.Any<CreateSubmissionCommand>(), Arg.Any<CancellationToken>()).Returns(Result<Submission>.Created(SubmissionWithToken()));
        var endpoint = Factory.Create<CreateOnBehalf>(
            _mediator, Substitute.For<ISubmissionPersonalizer>(), Substitute.For<ITenantContext>());

        var response = await endpoint.ExecuteAsync(
            new CreateSubmissionOnBehalfRequest { FormId = 123, JsonData = "{}" }, TestContext.Current.CancellationToken);

        ((Created<SubmissionModel>)response.Result).Value!.Token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task GetByToken_SubmissionHasToken_ResponseCarriesToken()
    {
        _mediator.Send(Arg.Any<GetByTokenQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new ResumedSubmission(SubmissionWithToken(), CanReadDefinition: false)));
        var endpoint = Factory.Create<GetByToken>(_mediator);

        var response = await endpoint.ExecuteAsync(
            new GetByTokenRequest { FormId = 123, SubmissionToken = "t" }, TestContext.Current.CancellationToken);

        ((Ok<SubmissionDetailsModel>)response.Result).Value!.Token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Map_Default_OmitsToken() =>
        SubmissionMapper.Map<SubmissionModel>(SubmissionWithToken()).Token.Should().BeNull();

    [Fact]
    public void MapWithToken_SubmissionHasToken_ReturnsIt() =>
        SubmissionMapper.MapWithToken<SubmissionModel>(SubmissionWithToken()).Token.Should().NotBeNullOrEmpty();

    [Fact]
    public void MapToSubmissionDetails_SubmissionHasToken_OmitsIt() =>
        SubmissionMapper.MapToSubmissionDetails(SubmissionWithToken()).Token.Should().BeNull();

    private static Submission SubmissionWithToken()
    {
        var submission = Submission.Create(456, new SubmissionCreateArgs(
            TenantId: SampleData.TENANT_ID, FormId: 123L, FormDefinitionId: 1L, JsonData: "{}"));
        submission.UpdateToken(new Token(24));
        return submission;
    }
}
