using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class DraftReviewEvaluator(HttpClient client, string artifactDigest, string surveyCoreVersion)
{
    internal const string Path = "/api/internal/draft-reviews/evaluate";
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const string Unavailable = "The paired draft evaluator is unavailable.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true
    };

    internal async Task<Result<ReviewEvaluation>> EvaluateAsync(ScopedDraftRequest requestInput, ReviewBase source, CancellationToken ct)
    {
        var (owner, input) = requestInput;
        if (client.BaseAddress?.Scheme != Uri.UriSchemeHttps || source.Version != input.Version || input.OperationInput is null)
        {
            return Result.Unavailable(Unavailable);
        }
        var call = EvaluationRequest.Create(owner, source, input.OperationInput);
        return await SendAsync(call, input.JsonData, ct);
    }

    private async Task<Result<ReviewEvaluation>> SendAsync(EvaluationRequest call, string? supplied, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(call, options: Json) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            return await ReadAsync(reply, (call, supplied), deadline.Token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Result.Unavailable(Unavailable);
        }
    }

    private async Task<Result<ReviewEvaluation>> ReadAsync(HttpResponseMessage reply, (EvaluationRequest Request, string? Supplied) call, CancellationToken ct)
    {
        if (reply.StatusCode == HttpStatusCode.BadRequest)
        {
            return Result.Invalid(new ValidationError("The evaluator refused the proposed operations."));
        }
        if (reply.StatusCode != HttpStatusCode.OK)
        {
            return Result.Unavailable(Unavailable);
        }
        await reply.Content.LoadIntoBufferAsync(MaxResponseBytes, ct);
        var result = await reply.Content.ReadFromJsonAsync<EvaluationReply>(Json, ct);
        if (result is null || !result.Matches(call.Request) || result.EvaluatorDigest != artifactDigest || result.SurveyCoreVersion != surveyCoreVersion)
        {
            return Result.Unavailable(Unavailable);
        }
        var evaluation = result.Evaluation();
        var valid = evaluation.ValidateCandidate(call.Supplied);
        return valid.IsSuccess ? evaluation : valid;
    }

    private sealed record EvaluationRequest(string RequestId, string TenantId, string FormId, string BaseVersion,
        string BaseJson, string OperationsJson, string BaseDigest, string OperationsDigest)
    {
        internal static EvaluationRequest Create(DraftReceiptOwner owner, ReviewBase source, string operations) =>
            new(Guid.NewGuid().ToString("D"), owner.TenantId.ToString(CultureInfo.InvariantCulture), owner.FormId.ToString(CultureInfo.InvariantCulture),
                source.Version.ToString(CultureInfo.InvariantCulture), source.JsonData, operations, Digest(source.JsonData), Digest(operations));

        private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private sealed record EvaluationReply(string RequestId, string TenantId, string FormId, string BaseVersion,
        string BaseDigest, string OperationsDigest, string CandidateJson, ImmutableArray<ReviewFinding> Findings,
        ImmutableArray<ReviewFinding> Introduced, ImmutableArray<ReviewFinding> ReviewWarnings, string EvaluatorDigest, string SurveyCoreVersion)
    {
        internal bool Matches(EvaluationRequest request) =>
            RequestId == request.RequestId && TenantId == request.TenantId && FormId == request.FormId && BaseVersion == request.BaseVersion
            && BaseDigest == request.BaseDigest && OperationsDigest == request.OperationsDigest && CandidateJson is not null
            && Valid(Findings) && Valid(Introduced) && Valid(ReviewWarnings);

        private static bool Valid(ImmutableArray<ReviewFinding> findings) => !findings.IsDefault && findings.All(f =>
            f is { RuleId.Length: > 0, Message: not null, Pointer: not null, Severity: "info" or "warning" or "error" });

        internal ReviewEvaluation Evaluation() => new(CandidateJson, Findings, Introduced, ReviewWarnings, EvaluatorDigest, SurveyCoreVersion);
    }
}
