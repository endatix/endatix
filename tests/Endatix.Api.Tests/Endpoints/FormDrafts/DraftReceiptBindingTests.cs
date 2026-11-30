using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Api.Setup;
using Endatix.Api.Tests.Setup;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Identity;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

[Collection(nameof(ApiDocsHostCollection))]
public sealed class DraftReceiptBindingTests
{
    private readonly IMediator _mediator = Substitute.For<IMediator>();
    private static readonly Guid _key = Guid.NewGuid();

    [Theory]
    [InlineData("PUT")]
    [InlineData("POST")]
    public async Task ExecuteAsync_KeyedRequest_BindsExactInputAndReviewedVersion(string method)
    {
        // Arrange
        var response = new DraftResponse(9, "{}", "hash", null, false, null, null, 0) { Outcome = "unchanged" };
        var input = new DraftReceiptRequest(_key, 9, " [2, 1] ", method == "PUT" ? "{}" : null);
        _mediator.Send(Arg.Is<WriteDraft>(r => r.Equals(new KeyedReplaceDraft(15, input))), Arg.Any<CancellationToken>())
            .Returns(Result.Success(response));
        _mediator.Send(new RecoverDraftReceipt(15, input), Arg.Any<CancellationToken>()).Returns(Result.Success(response));
        await using var host = await HostAsync();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("Idempotency-Key", _key.ToString());
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"9\"");

        // Act
        using var reply = method == "PUT"
            ? await client.PutAsJsonAsync("/api/forms/15/draft", new { jsonData = "{}", operationInput = input.OperationInput }, TestContext.Current.CancellationToken)
            : await client.PostAsJsonAsync("/api/forms/15/draft/receipt", new { operationInput = input.OperationInput }, TestContext.Current.CancellationToken);

        // Assert
        reply.StatusCode.Should().Be(HttpStatusCode.OK);
        reply.Headers.ETag!.Tag.Should().Be("\"9\"");
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Put_MalformedKey_RefusesInsteadOfWritingWithoutAReceipt(string header)
    {
        await using var host = await HostAsync();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Idempotency-Key", header);
        client.DefaultRequestHeaders.Add("If-Draft-Baseline", new string('a', 64));
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        using var reply = await client.PutAsJsonAsync("/api/forms/15/draft", new { jsonData = "{}" }, TestContext.Current.CancellationToken);
        reply.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _mediator.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Put_EmptyHeader_DoesNotDropTheOperationKey()
    {
        await using var host = await HostAsync();
        var endpoint = FastEndpoints.Factory.Create<Replace>(_mediator);
        endpoint.HttpContext.Request.Headers["Idempotency-Key"] = "";
        endpoint.HttpContext.Request.Headers["If-Draft-Baseline"] = new string('a', 64);
        endpoint.HttpContext.Request.Headers.IfMatch = "\"0\"";
        var reply = await endpoint.ExecuteAsync(new() { FormId = 15, JsonData = "{}" }, TestContext.Current.CancellationToken);
        reply.Result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>().Which.StatusCode.Should().Be(400);
        _mediator.ReceivedCalls().Should().BeEmpty();
    }

    private Task<ApiDocsHost> HostAsync() => ApiDocsHost.StartWithPipelineAsync((app, _) =>
    {
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimNames.Permission, Actions.Forms.Edit)], "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.UseEndatixApi(options => { options.UseCors = false; options.UseExceptionHandler = false; options.Docs.Enabled = false; });
    }, services =>
    {
        services.AddAuthentication();
        services.AddAuthorization();
        services.AddSingleton(_mediator);
    }, [typeof(Replace), typeof(ReplaceValidator), typeof(RecoverReceipt), typeof(RecoverReceiptValidator)]);
}
