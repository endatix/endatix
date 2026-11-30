using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class DraftReviewTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly DraftReceiptOwner Owner = new(17, 12, 123);
    private static readonly ReviewLogin Login = new("local", Guid.NewGuid(), Guid.NewGuid(), "endatix-login");
    private const string Operations = """[{"op":"replace","path":"/title","value":"After"}]""";
    private const string Candidate = """{"title":"After"}""";
    private static readonly DraftReceiptRequest Input = new(Guid.NewGuid(), 0, Operations, Candidate);

    [Fact]
    public void Prepare_VerifiedCandidate_StoresPendingReviewWithoutSpendingTheOperationKey()
    {
        var review = Prepare().Value;

        Assert.Equal(Owner, review.Owner);
        Assert.Equal(Input, review.Input);
        Assert.Equal(Candidate, review.Evaluation.CandidateJson);
        Assert.NotEqual(Input.Key, review.CommitKey);
        Assert.NotEqual(Guid.Empty, review.CommitKey);
        Assert.Equal(Now.AddMinutes(10), review.ExpiresAt);
        Assert.Null(review.Receipt);
    }

    private static Result<DraftReview> Prepare() => DraftReview.Prepare(
        new(Owner, Login, Input), new(new(0, """{"title":"Before"}""", "base-hash"),
        new(Candidate, [], [], [], "artifact-pin", "3.2.5")), Now);

    [Theory]
    [InlineData("issuer")]
    [InlineData("initiator")]
    [InlineData("subject")]
    [InlineData("tenant")]
    [InlineData("version")]
    [InlineData("base")]
    [InlineData("binding")]
    [InlineData("expiry")]
    public void Confirm_DifferentAuthorityOrMaterial_NeverOffersAWrite(string mismatch)
    {
        var review = Prepare().Value;
        var consent = Confirmation(review);
        var current = review.Source;
        var when = Now;
        switch (mismatch)
        {
            case "issuer":
                consent = consent with { Login = consent.Login with { Issuer = "other" } };
                break;
            case "initiator":
                consent = consent with { Login = Login };
                break;
            case "subject":
                consent = consent with { Owner = Owner with { UserId = 111 } };
                break;
            case "tenant":
                consent = consent with { Owner = Owner with { TenantId = 18 } };
                break;
            case "version":
                current = current with { Version = 1 };
                break;
            case "base":
                current = current with { JsonData = "{}" };
                break;
            case "binding":
                consent = consent with { Binding = "changed" };
                break;
            case "expiry":
                when = review.ExpiresAt;
                break;
        }
        Assert.False(review.Confirm(consent, current, when).IsSuccess);
        Assert.Null(review.Receipt);
    }

    [Fact]
    public void Confirm_CurrentIndependentLogin_UsesPrivateKeyAndOnlyStoredCandidate()
    {
        var review = Prepare().Value;
        var write = review.Confirm(Confirmation(review), review.Source, Now);
        Assert.Equal(Input with { Key = review.CommitKey }, write.Value);
    }

    private static ReviewConfirmation Confirmation(DraftReview review) =>
        new(Owner, Login with { SessionId = Guid.NewGuid() }, review.Id, review.Binding, 0);

    [Theory]
    [InlineData("saved", 1)]
    [InlineData("unchanged", 0)]
    public void Recover_AfterAcceptance_ReturnsOriginalReceiptForExactInputOnly(string outcome, long version)
    {
        var review = Prepare().Value;
        var result = new DraftResponse(version, Candidate, "original", null, false, null, null, 0) { Outcome = outcome };
        var receipt = DraftReceipt.Record(Owner, review.Confirm(Confirmation(review), review.Source, Now).Value, result);
        var assertion = Guid.NewGuid();
        Assert.True(review.RecordAcceptance(receipt, assertion).IsSuccess);
        Assert.Equal(assertion, review.RedeemedAssertionId);
        Assert.Equal(result, review.Replay(review.Request).Value.Receipt);
        Assert.False(review.Replay(review.Request with { Input = Input with { OperationInput = Operations + " " } }).IsSuccess);
        Assert.False(review.Confirm(Confirmation(review), review.Source, Now).IsSuccess);
    }

    [Fact]
    public void RecordAcceptance_OrdinaryReceiptWithPublicPrepareKey_DoesNotAcceptReview()
    {
        var review = Prepare().Value;
        var result = new DraftResponse(1, Candidate, "hash", null, true, null, null, 1) { Outcome = "saved" };
        Assert.False(review.RecordAcceptance(DraftReceipt.Record(Owner, Input, result), Guid.NewGuid()).IsSuccess);
        Assert.Null(review.Receipt);
    }

    [Theory]
    [InlineData(true, ResultStatus.Invalid)]
    [InlineData(false, ResultStatus.Ok)]
    public void Prepare_OnlyIntroducedErrorsBlockOtherwiseValidProposals(bool introduced, ResultStatus expected)
    {
        var finding = new ReviewFinding("expression/read-only", "error", "Expression is read only.", "/elements/0");
        var evaluation = new ReviewEvaluation(Candidate, [finding], introduced ? [finding] : [], [], "pin", "3.2.5");
        var result = DraftReview.Prepare(new(Owner, Login, Input), new(new(0, "{}", "base"), evaluation), Now);
        Assert.Equal(expected, result.Status);
    }

    [Theory]
    [InlineData("[]", "{}")]
    [InlineData("[{}]", """{"a":0,"a":1}""")]
    [InlineData("""[{"path":"/x","path":"/y"}]""", "{}")]
    [InlineData("[{}]", """{"n":9007199254740993}""")]
    [InlineData("[{}]", """{"n":1.0000000000000000000001}""")]
    public void Validate_AmbiguousOrLossyInput_IsNotSentToTheEvaluator(string operations, string source)
    {
        var request = Input with { OperationInput = operations };
        Assert.Equal(ResultStatus.Invalid, ReviewJson.Validate(new(0, source, "base"), request).Status);
    }

    [Theory]
    [InlineData(512, ResultStatus.Ok)]
    [InlineData(513, ResultStatus.Invalid)]
    public void Validate_OperationCount_StopsAtTheBound(int count, ResultStatus expected)
    {
        var operation = """{"op":"test","path":"","value":{}}""";
        var patch = "[" + string.Join(",", Enumerable.Repeat(operation, count)) + "]";
        var request = Input with { OperationInput = patch };
        Assert.Equal(expected, ReviewJson.Validate(new(0, "{}", "base"), request).Status);
    }
}
