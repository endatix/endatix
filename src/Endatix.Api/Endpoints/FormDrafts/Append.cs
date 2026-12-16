using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using FluentValidation;
using MediatR;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Journal emissions from one editor save and the resulting survey.</summary>
public sealed class AppendRequest : DraftWriteRequest
{
    /// <summary>The client's save sequence, echoed in the response.</summary>
    public int SaveNo { get; set; }
    /// <summary>Client-supplied editing session identifier, up to 128 UTF-16 code units.</summary>
    public string ClientSessionId { get; set; } = "";
    /// <summary>Journal emissions in their original order, including repeated sequence numbers.</summary>
    public JsonElement[] Records { get; set; } = [];
    /// <summary>The full JSON after applying every edit in this batch.</summary>
    public string JsonData { get; set; } = "";
    /// <summary>The writer's hash, stored on the final journal row for replay verification.</summary>
    public string ContentHash { get; set; } = "";
    /// <summary>Complete survey documents after the required one-based interior record offsets.
    /// Omit when no interior draft snapshot is due. A terminal draft snapshot uses JsonData instead.</summary>
    /// <remarks>Start with recordsSinceSnapshot from the matching ETag. Count records in intervals of 200
    /// (100 if the terminal JsonData exceeds 500,000 UTF-8 bytes). If the starting count is already at
    /// least the interval, the server snapshots the previous head and starts at zero. Otherwise the first
    /// draft snapshot is due after interval minus starting count. Send every interior boundary exactly once,
    /// in order. A refused batch writes nothing.</remarks>
    public DraftSnapshot[] Snapshots { get; set; } = [];
}

/// <summary>Validates the batch envelope; the server does not replay the records.</summary>
public sealed class AppendValidator : Validator<AppendRequest>
{
    /// <summary>The most journal records one autosave batch may carry.</summary>
    public const int MAX_RECORDS = 1000;

    /// <summary>Requires journal records and the resulting survey.</summary>
    public AppendValidator()
    {
        Include(new DraftRequestValidator());
        RuleFor(x => x.JsonData).NotEmpty();
        RuleFor(x => x.Records).Cascade(CascadeMode.Stop).NotEmpty().Must(records => records.Length <= MAX_RECORDS)
            .WithMessage($"An autosave batch holds at most {MAX_RECORDS} records.");
        RuleFor(x => x.Snapshots).NotNull();
        RuleForEach(x => x.Records).Must(record => record.ValueKind == JsonValueKind.Object);
        RuleFor(x => x.ClientSessionId).Cascade(CascadeMode.Stop).NotEmpty()
            .Must(id => DraftJournalBatch.EditorSessionIdError(id) is null)
            .WithMessage(request => DraftJournalBatch.EditorSessionIdError(request.ClientSessionId)!);
        RuleFor(x => x.ContentHash).Matches(@"\A[a-fA-F0-9]{64}\z").NotEmpty();
        RuleFor(x => x.SaveNo).GreaterThanOrEqualTo(0);
    }
}

/// <summary>Acknowledges a save with its new version, server-computed hash, and number of journal
/// records since the most recent draft snapshot at that version.</summary>
public sealed record AppendResponse(long Version, string ContentHash, int SaveNo, int RecordsSinceSnapshot);

/// <summary>Appends an autosave to a draft's journal.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class Append(IMediator mediator) : DraftWriteEndpoint<AppendRequest, DraftAppended, AppendResponse>(mediator)
{
    /// <inheritdoc/>
    protected override Http Verb => Http.PATCH;
    /// <inheritdoc/>
    protected override string Purpose => "Append an autosave to a form draft";
    /// <inheritdoc/>
    protected override IRequest<Result<DraftAppended>> Command(AppendRequest request, long version, string? baselineToken) =>
        new AppendDraft(request.FormId, version, new DraftJournalBatch(request.ClientSessionId,
            request.Records.Select(record => record.GetRawText()).ToArray(), request.JsonData, request.ContentHash)
        { Snapshots = request.Snapshots })
        { BaselineToken = baselineToken };
    /// <inheritdoc/>
    protected override long VersionOf(DraftAppended saved) => saved.Version;
    /// <inheritdoc/>
    protected override AppendResponse Map(AppendRequest request, DraftAppended saved) =>
        new(saved.Version, saved.ContentHash, request.SaveNo, saved.RecordsSinceSnapshot);
}
