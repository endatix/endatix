using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Tests.Entities;

public sealed class FormPublicationTests
{
    [Theory]
    [InlineData(false, "checked")]
    [InlineData(true, "refused")]
    public void FinishCheck_CheckOnlyRetainsReportAndNeverCommits(bool blocking, string expected)
    {
        var draft = FormDraft.ForLegacyUpgrade(Form.Create(2, new FormCreateArgs(1, "Form")));
        var options = new PublicationOptions("keep_all", null, []) { Mode = "check", BaselineToken = "baseline" };
        var publication = new FormPublication(new(1, 2, new Actor("user", 7)), draft, options);
        publication.BeginCheck();
        FormCheckFinding finding = new("key", "code", blocking ? "error" : "warning", blocking, !blocking, "Finding", new());

        publication.FinishCheck(new("0", draft.ContentHash, blocking ? "block" : "warn", [finding]));

        Assert.Equal(expected, publication.Status);
        Assert.NotNull(publication.CompletedAt);
        Assert.Null(publication.CommittedAt);
        Assert.Equal("baseline", publication.View().BaselineToken);
        Assert.Equal("key", publication.View().Findings!.Findings.Single().Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordCommit_OnlyTheCurrentlySelectedRowCanBeUnchanged(bool recordFromForm)
    {
        var form = Form.Create(2, new FormCreateArgs(1, "Form"));
        var previous = FormDefinition.Create(17, 1);
        var live = FormDefinition.Create(18, 1);
        form.AddFormDefinition(previous);
        form.AddFormDefinition(live);
        var publication = new FormPublication(new(1, form.Id, Actor.System), FormDraft.ForLegacyUpgrade(form),
            new PublicationOptions("keep_all", null, []));
        publication.BeginCheck();
        publication.FinishCheck(new("0", publication.ContentHash, "pass", []));
        form.SetActiveFormDefinition(live);

        Assert.Throws<InvalidOperationException>(() => publication.RecordCommit(previous, 1, unchanged: true));
        Assert.Throws<InvalidOperationException>(() => publication.RecordCommit(previous, 1, unchanged: false));
        Assert.Null(publication.DefinitionId);
        if (recordFromForm)
        {
            publication.RecordActiveCommit(form, 2, unchanged: true);
        }
        else
        {
            publication.RecordCommit(form.ActiveDefinition!, 2, unchanged: true);
        }
        Assert.Equal(live.Id, publication.DefinitionId);
        Assert.Equal("unchanged", publication.Outcome);
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 2)]
    public void RecordCommit_DefinitionOwnedElsewhere_LeavesReceiptUnset(long tenantId, long formId)
    {
        var form = Form.Create(2, new FormCreateArgs(1, "Publishing form"));
        var publication = new FormPublication(new(1, form.Id, Actor.System), FormDraft.ForLegacyUpgrade(form),
            new PublicationOptions("keep_all", null, []));
        publication.BeginCheck();
        publication.FinishCheck(new("0", publication.ContentHash, "pass", []));
        var owner = Form.Create(formId, new FormCreateArgs(tenantId, "Historical owner"));
        var history = FormDefinition.Create(17, tenantId);
        owner.AddFormDefinition(history);

        Assert.Throws<InvalidOperationException>(() => publication.RecordCommit(history, 1, unchanged: true));
        Assert.Null(publication.DefinitionId);
        Assert.Null(publication.DefinitionNumber);
        Assert.Null(publication.CommittedAt);
        Assert.Equal("committing", publication.Status);
    }

    [Theory]
    [InlineData("error", true, "refused")]
    [InlineData("warning", false, "refused")]
    [InlineData("warning", true, "refused")]
    [InlineData("info", false, "committing")]
    public void FinishCheck_LegacyKeysNeverAuthorizeFindings(string severity, bool acknowledged, string status)
    {
        // Arrange
        var draft = FormDraft.ForLegacyUpgrade(Form.Create(2, new FormCreateArgs(1, "Form")));
        var request = new PublicationOptions("keep_all", null, acknowledged ? ["key"] : []);
        var publication = new FormPublication(new(1, 2, new Actor("user", 7)), draft, request);
        publication.BeginCheck();
        FormCheckFinding finding = new("key", "code", severity, severity == "error", severity == "warning", "Finding", new());
        FormCheckReport report = new("0", draft.ContentHash, "warn", [finding]);

        // Act
        publication.FinishCheck(report);

        // Assert
        Assert.Equal(status, publication.Status);
        Assert.Equal(status == "refused", publication.CompletedAt.HasValue);
        Assert.Equal("key", publication.View().Findings!.Findings.Single().Key);
    }

    [Fact]
    public void FinishCheck_ProofMatchesTheScopeAndReorderedObjectMembers_AcceptsConsent()
    {
        // Act
        var publication = CheckReviewedProofAt((1, 2, "first"));

        // Assert
        Assert.Equal("committing", publication.Status);
        Assert.True(publication.HasCheckedWarningConsent());
    }

    [Theory]
    [InlineData(1, 2, "second")]
    [InlineData(2, 2, "first")]
    [InlineData(1, 3, "first")]
    public void FinishCheck_ProofReviewedInADifferentScope_Refuses(long tenant, long form, string baseline)
    {
        // Act
        var publication = CheckReviewedProofAt((tenant, form, baseline));

        // Assert
        Assert.Equal("refused", publication.Status);
        Assert.False(publication.HasCheckedWarningConsent());
    }

    private static FormPublication CheckReviewedProofAt((long Tenant, long Form, string Baseline) scope)
    {
        var review = AtScope((1, 2, "first"));
        var findings = new FormCheckReport("0", review.ContentHash, "warn",
            [new("key", "code", "warning", false, true, "Finding", new(), JsonSerializer.SerializeToElement(new { a = 1, b = 2 }))]);
        var finding = Assert.Single(review.WithReviewTokens(findings, new byte[32]).Findings);
        var publication = AtScope(scope, new(finding.Key, finding.ReviewToken!));
        var reordered = finding with { Data = JsonSerializer.SerializeToElement(new { b = 2, a = 1 }) };
        publication.BeginCheck();
        publication.FinishCheck(publication.WithReviewTokens(findings with { Findings = [reordered] }, new byte[32]));
        return publication;
    }

    [Fact]
    public void FinishCheck_TwoMeaningsWithTheSameKey_AddsABlocker()
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        FormCheckFinding warning = new("same-key", "code", "warning", false, true, "First meaning", new());
        var report = new FormCheckReport("0", review.ContentHash, "warn", [warning, warning with { Message = "Second meaning" }]);

        // Act
        var checkedReport = review.WithReviewTokens(report, new byte[32]);

        // Assert
        var blocker = Assert.Single(checkedReport.Findings, finding => finding.Blocking);
        Assert.Equal("publication/ambiguous-warning", blocker.Key);
        Assert.Null(blocker.ReviewToken);
    }

    [Fact]
    public void WithReviewTokens_OnlyChangesWhenTheFindingOwnFormatSetChanges()
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        var first = FormatWarning(10, 10);
        var second = FormatWarning(20, 20);
        var widerFirst = FormatWarning(10, 20, 10);
        var report = new FormCheckReport("0", review.ContentHash, "warn", [first]);

        // Act
        var original = review.WithReviewTokens(report, new byte[32]);
        var expanded = review.WithReviewTokens(report with { Findings = [first, second] }, new byte[32]);
        var wider = review.WithReviewTokens(report with { Findings = [second, widerFirst] }, new byte[32]);
        var reordered = review.WithReviewTokens(report with { Findings = [FormatWarning(10, 10, 20)] }, new byte[32]);

        // Assert
        Assert.Equal(first.Group!.Affects, expanded.Findings[0].Group!.Affects);
        Assert.Equal(original.Findings[0].ReviewToken, expanded.Findings[0].ReviewToken);
        Assert.NotEqual(original.Findings[0].ReviewToken, wider.Findings[1].ReviewToken);
        Assert.Equal(wider.Findings[1].ReviewToken, reordered.Findings[0].ReviewToken);
        Assert.Equal(expanded.Findings[1].ReviewToken, wider.Findings[0].ReviewToken);
    }

    [Fact]
    public void WithReviewTokens_CopyOfAProducerFinding_BindsItsVisibleMessage()
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        var trusted = FormatWarning(10, 10);
        var copy = trusted with { Message = "Extension message" };
        var report = new FormCheckReport("0", review.ContentHash, "warn", [copy]);

        // Act
        var original = review.WithReviewTokens(report, new byte[32]);
        var edited = review.WithReviewTokens(report with { Findings = [copy with { Message = "Different extension message" }] }, new byte[32]);

        // Assert
        Assert.NotEqual(original.Findings[0].ReviewToken, edited.Findings[0].ReviewToken);
    }

    private static FormCheckFinding FormatWarning(int format, params int[] affected)
    {
        FormCheckFinding finding = new($"collision:{format}", "collision", "warning", false, true, "Collision", new())
        {
            Group = new("collision-group", "Collision", ["Same title"])
        };
        FindingReviewDetails.RecordProducerDetails(finding, new(JsonSerializer.SerializeToElement(new { column = "id" }),
            affected.Select(id => JsonSerializer.SerializeToElement(new { id })).ToArray()));
        return finding;
    }

    private static FormPublication AtScope((long Tenant, long Form, string Baseline) scope, AcknowledgedFindingProof? proof = null)
    {
        var draft = FormDraft.ForLegacyUpgrade(Form.Create(scope.Form, new FormCreateArgs(scope.Tenant, "Form")));
        return new(new(scope.Tenant, scope.Form, Actor.System), draft,
            new("keep_all", null, []) { BaselineToken = scope.Baseline, AcknowledgedFindingProofs = proof is null ? null : [proof] });
    }
}
