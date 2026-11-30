using System.Text;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Core.Infrastructure.Result;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

public sealed class DraftReviewHttpTests
{
    [Fact]
    public async Task PrepareInput_AfterRouteOnlyBinding_PreservesExactOperationText()
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/json";
        using var body = new MemoryStream("""{"operationsJson":"[  ]","jsonData":"{}"}"""u8.ToArray());
        http.Request.Body = body;
        http.Request.ContentLength = body.Length;
        var ct = TestContext.Current.CancellationToken;
        _ = await new RequestBinder<EmptyRequest>().BindAsync(new BinderContext(http, [], null!, false, []), ct);
        var input = await ReviewHttp.PrepareInput(http.Request, ct);
        Assert.Equal("[  ]", input.Value.OperationsJson);
    }

    [Theory]
    [InlineData("""{"binding":"displayed"}""", ResultStatus.Ok)]
    [InlineData("""{"binding":"first","binding":"second"}""", ResultStatus.Invalid)]
    [InlineData("""{"binding":"displayed","jsonData":"{}"}""", ResultStatus.Invalid)]
    [InlineData("""{"binding":"displayed","draftReviewMode":"auto"}""", ResultStatus.Invalid)]
    [InlineData("""{"binding":null}""", ResultStatus.Invalid)]
    public async Task ConfirmInput_AllowsOnlyTheDisplayedBinding(string json, ResultStatus status)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "application/json";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        request.Body = body;
        var result = await ReviewHttp.ConfirmInput(request, TestContext.Current.CancellationToken);
        Assert.Equal(status, result.Status);
    }

    [Theory]
    [InlineData("text/plain", 20)]
    [InlineData("application/json", 257)]
    [InlineData("application/json", null)]
    public async Task ConfirmInput_RejectsForeignContentTypesAndOversizeBodiesEvenWithoutContentLength(string contentType, int? length)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = contentType;
        using var body = new MemoryStream(Encoding.UTF8.GetBytes("{\"binding\":\"" + new string('a', 257) + "\"}"));
        request.Body = body;
        request.ContentLength = length;
        var input = await ReviewHttp.ConfirmInput(request, TestContext.Current.CancellationToken);
        Assert.Equal(ResultStatus.Invalid, input.Status);
    }
}
