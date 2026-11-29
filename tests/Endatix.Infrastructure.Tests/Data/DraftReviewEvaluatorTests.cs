using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Features.FormDrafts;

namespace Endatix.Infrastructure.Tests.Data;

public sealed class DraftReviewEvaluatorTests
{
    private const string Candidate = """{"title":"After"}""";
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, ResultStatus.Invalid)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ResultStatus.Unavailable)]
    [InlineData(HttpStatusCode.Redirect, ResultStatus.Unavailable)]
    [InlineData(HttpStatusCode.OK, ResultStatus.Unavailable)]
    public async Task Evaluate_NoAuthenticatedEvaluation_NeverProducesACandidate(HttpStatusCode response, ResultStatus expected)
    {
        using var client = new HttpClient(new FailedEvaluation(response)) { BaseAddress = new Uri("https://paired.test") };
        var evaluator = new DraftReviewEvaluator(client, Pin, "3.2.5");
        var input = new DraftReceiptRequest(Guid.NewGuid(), 0, "[]", "{}");
        var result = await evaluator.EvaluateAsync(new(new(17, 19, 7), input), new(0, "{}", "base"), TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Status);
    }

    private sealed class FailedEvaluation(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("not evaluation JSON") });
    }

    [Theory]
    [InlineData("http://paired.test", Pin, "3.2.5")]
    [InlineData("https://user@paired.test", Pin, "3.2.5")]
    [InlineData("https://paired.test/callback", Pin, "3.2.5")]
    [InlineData("https://paired.test", "not-a-pin", "3.2.5")]
    [InlineData("https://paired.test", Pin, "other")]
    public void ConfiguredOrigin_RefusesUnpairedTargetsOrBuilds(string origin, string pin, string version)
    {
        var options = new DraftReviewOptions { EvaluatorOrigin = origin, EvaluatorDigest = pin,
            EvaluatorCertificateSha256 = Pin, SurveyCoreVersion = version };
        Assert.Null(options.ConfiguredOrigin());
    }

    [Fact]
    public void ConfiguredOrigin_PinnedHttpsPair_SelectsConfiguredOrigin()
    {
        var options = new DraftReviewOptions { EvaluatorOrigin = "https://paired.test", EvaluatorDigest = Pin,
            EvaluatorCertificateSha256 = Pin, SurveyCoreVersion = "3.2.5" };
        Assert.Equal(new Uri("https://paired.test"), options.ConfiguredOrigin());
    }

    [Theory]
    [InlineData(null, ResultStatus.Ok)]
    [InlineData("candidateJson", ResultStatus.Invalid)]
    [InlineData("baseDigest", ResultStatus.Unavailable)]
    [InlineData("operationsDigest", ResultStatus.Unavailable)]
    [InlineData("requestId", ResultStatus.Unavailable)]
    [InlineData("evaluatorDigest", ResultStatus.Unavailable)]
    [InlineData("surveyCoreVersion", ResultStatus.Unavailable)]
    public async Task Evaluate_BindsTheTrustedReplyToTheExactReadAndBuild(string? mismatch, ResultStatus status)
    {
        using var client = new HttpClient(new EvaluatorFixture(mismatch)) { BaseAddress = new Uri("https://paired.test") };
        var evaluator = new DraftReviewEvaluator(client, Pin, "3.2.5");
        var input = new DraftReceiptRequest(Guid.NewGuid(), 0, """[{"op":"add","path":"/title","value":"After"}]""", Candidate);
        var source = new ReviewBase(0, "{}", "forms-hash");
        var evaluation = await evaluator.EvaluateAsync(new(new(17, 19, 7), input), source, TestContext.Current.CancellationToken);
        Assert.Equal(status, evaluation.Status);
        if (evaluation.IsSuccess)
        {
            Assert.Equal(Candidate, evaluation.Value.CandidateJson);
        }
    }

    private sealed class EvaluatorFixture(string? mismatch) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(new Uri("https://paired.test/api/internal/draft-reviews/evaluate"), request.RequestUri);
            var reply = (await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
            Assert.Equal("{}", reply["baseJson"]!.GetValue<string>());
            Assert.Equal("44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a", reply["baseDigest"]!.GetValue<string>());
            Assert.False(reply.ContainsKey("candidateJson"));
            _ = reply.Remove("baseJson");
            _ = reply.Remove("operationsJson");
            reply["candidateJson"] = Candidate;
            reply["findings"] = new JsonArray();
            reply["introduced"] = new JsonArray();
            reply["reviewWarnings"] = new JsonArray();
            reply["evaluatorDigest"] = Pin;
            reply["surveyCoreVersion"] = "3.2.5";
            if (mismatch != null)
            {
                reply[mismatch] = "{}";
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply) };
        }
    }
}
