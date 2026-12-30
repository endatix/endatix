using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Tests.TestUtils;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;

namespace Endatix.Core.Tests.Entities;

public sealed class FormPublicationTests
{
    private static readonly byte[] _signingKey = new byte[32];

    [Theory]
    [InlineData(false, "checked")]
    [InlineData(true, "refused")]
    public void FinishCheck_CheckRun_KeepsTheReportAndNeverCommits(bool blocking, string expected)
    {
        // Arrange
        var publication = AtScope((1, 2, "baseline"), mode: FormPublication.CHECK);
        publication.BeginCheck();
        FormCheckFinding finding = new("key", "code", blocking ? "error" : "warning", blocking, !blocking, "Finding", new());

        // Act
        publication.FinishCheck(new("0", publication.ContentHash, blocking ? "block" : "warn", [finding]));

        // Assert
        Assert.Equal(expected, publication.Status);
        Assert.NotNull(publication.CompletedAt);
        Assert.Null(publication.CommittedAt);
        Assert.Equal("baseline", publication.View().BaselineToken);
        Assert.Equal("key", publication.View().Findings!.Findings.Single().Key);
    }

    [Theory]
    [InlineData("error", "refused")]
    [InlineData("warning", "refused")]
    [InlineData("info", "committing")]
    public void FinishCheck_PublishWithoutProofs_RefusesBlockersAndWarnings(string severity, string status)
    {
        // Arrange
        var publication = AtScope((1, 2, "baseline"));
        publication.BeginCheck();
        FormCheckFinding finding = new("key", "code", severity, severity == "error", severity == "warning", "Finding", new());

        // Act
        publication.FinishCheck(new("0", publication.ContentHash, "warn", [finding]));

        // Assert
        Assert.Equal(status, publication.Status);
        Assert.Equal(status == "refused", publication.CompletedAt.HasValue);
        Assert.Equal("key", publication.View().Findings!.Findings.Single().Key);
    }

    [Fact]
    public void FinishCheck_ProofFromTheSameScopeAndReorderedData_AcceptsConsent()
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
    public void FinishCheck_ProofReviewedInAnotherScope_Refuses(long tenant, long form, string baseline)
    {
        // Act
        var publication = CheckReviewedProofAt((tenant, form, baseline));

        // Assert
        Assert.Equal("refused", publication.Status);
        Assert.False(publication.HasCheckedWarningConsent());
    }

    [Fact]
    public void WithReviewTokens_TwoMeaningsWithTheSameKey_AddsABlocker()
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        FormCheckFinding warning = new("same-key", "code", "warning", false, true, "First meaning", new());
        var report = new FormCheckReport("0", review.ContentHash, "warn", [warning, warning with { Message = "Second meaning" }]);

        // Act
        var checkedReport = review.WithReviewTokens(report, _signingKey);

        // Assert
        var blocker = Assert.Single(checkedReport.Findings, finding => finding.Blocking);
        Assert.Equal("publication/ambiguous-warning", blocker.Key);
        Assert.Null(blocker.ReviewToken);
    }

    [Theory]
    [InlineData(FormPublication.MAX_ACKNOWLEDGEMENTS, false)]
    [InlineData(FormPublication.MAX_ACKNOWLEDGEMENTS + 1, true)]
    public void WithReviewTokens_WarningsAtTheAcknowledgementLimit_BlockOnlyPastIt(int count, bool blocks)
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        var warnings = Enumerable.Range(0, count)
            .Select(i => new FormCheckFinding($"key-{i:D4}", "code", "warning", false, true, "Finding", new())).ToArray();

        // Act
        var checkedReport = review.WithReviewTokens(new FormCheckReport("0", review.ContentHash, "warn", warnings), _signingKey);

        // Assert
        Assert.Equal(blocks ? "block" : "warn", checkedReport.Outcome);
        Assert.Equal(blocks, checkedReport.Findings.Any(f => f.Key == "publication/too-many-warnings"));
        Assert.Equal(count, checkedReport.Findings.Count(f => f.ReviewToken is not null));
    }

    [Theory]
    [InlineData(FormPublication.MAX_ACKNOWLEDGED_KEY_LENGTH, false)]
    [InlineData(FormPublication.MAX_ACKNOWLEDGED_KEY_LENGTH + 1, true)]
    public void WithReviewTokens_WarningKeyAtTheLengthLimit_BlocksOnlyPastIt(int length, bool blocks)
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        FormCheckFinding warning = new(new string('k', length), "code", "warning", false, true, "Finding", new());

        // Act
        var checkedReport = review.WithReviewTokens(new FormCheckReport("0", review.ContentHash, "warn", [warning]), _signingKey);

        // Assert
        Assert.Equal(blocks ? "block" : "warn", checkedReport.Outcome);
    }

    [Fact]
    public void WithReviewTokens_ShortSigningKeyWithAWarning_Throws()
    {
        // Arrange
        var review = AtScope((1, 2, "baseline"));
        var report = new FormCheckReport("0", review.ContentHash, "warn", [new("key", "code", "warning", false, true, "Finding", new())]);

        // Act
        var issue = () => review.WithReviewTokens(report, new byte[16]);

        // Assert
        Assert.Throws<InvalidOperationException>(issue);
    }

    [Fact]
    public void HasCheckedWarningConsent_ReportOfAnotherDraft_IsFalse()
    {
        // Arrange
        var publication = AtScope((1, 2, "baseline"));
        publication.BeginCheck();
        var report = publication.WithReviewTokens(new("0", publication.ContentHash, "pass", [Info()]), _signingKey);

        // Act
        publication.FinishCheck(report with { DraftVersion = "9" });

        // Assert
        Assert.Equal("committing", publication.Status);
        Assert.False(publication.HasCheckedWarningConsent());
    }

    [Fact]
    public void RefuseUnverifiedCommit_Committing_RefusesWithAReviewBlocker()
    {
        // Arrange
        var publication = Committing(Form.Create(2, new FormCreateArgs(1, "Form")));

        // Act
        publication.RefuseUnverifiedCommit();

        // Assert
        Assert.Equal("refused", publication.Status);
        Assert.NotNull(publication.CompletedAt);
        Assert.Equal("publication/review-required", publication.View().Findings!.Findings.Single().Key);
    }

    [Fact]
    public void Publish_Committing_MakesAnInsertOnlyVersionLiveAndRaisesOneDefinitionEvent()
    {
        // Arrange
        var form = Form.Create(2, new FormCreateArgs(1, "Form"));
        var publication = Committing(form);

        // Act
        var definition = publication.Publish(form, 3);

        // Assert
        Assert.Same(definition, form.ActiveDefinition);
        Assert.Equal(2, form.Revision);
        Assert.IsType<FormDefinitionUpdatedEvent>(Assert.Single(form.DomainEvents));
        Assert.Equal(3, definition.Number);
        Assert.Equal(publication.DraftVersion, definition.PublishedFromDraftVersion);
        Assert.Equal(publication.ContentHash, definition.ContentHash);
        Assert.Equal(publication.JsonData, definition.JsonData);
        Assert.True(definition.IsPublishedVersion);
        Assert.Throws<InvalidOperationException>(() => definition.UpdateSchema("{}"));
        Assert.Throws<InvalidOperationException>(() => definition.UpdateDraftStatus(true));
    }

    [Fact]
    public void Publish_FormOfAnotherTenant_Throws()
    {
        // Arrange
        var publication = Committing(Form.Create(2, new FormCreateArgs(1, "Form")));

        // Act
        var publish = () => publication.Publish(Form.Create(2, new FormCreateArgs(9, "Other tenant")), 3);

        // Assert
        Assert.Throws<InvalidOperationException>(publish);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordActiveCommit_SavedLiveDefinitionOfItsForm_RecordsTheOutcome(bool unchanged)
    {
        // Arrange
        var form = Form.Create(2, new FormCreateArgs(SampleData.TENANT_ID, "Form"));
        form.AddFormDefinition(FormDefinitionFactory.CreateForTesting(formId: 2, formDefinitionId: 18));
        var publication = Committing(form);

        // Act
        publication.RecordActiveCommit(form, 4, unchanged);

        // Assert
        Assert.Equal("published", publication.Status);
        Assert.Equal(18, publication.DefinitionId);
        Assert.Equal(4, publication.DefinitionNumber);
        Assert.Equal(unchanged ? "unchanged" : "published", publication.Outcome);
        Assert.NotNull(publication.CommittedAt);
        Assert.Null(publication.CompletedAt);
    }

    [Fact]
    public void RecordActiveCommit_UnsavedLiveDefinition_LeavesTheReceiptUnset()
    {
        // Arrange
        var form = Form.Create(2, new FormCreateArgs(1, "Form"));
        form.AddFormDefinition(new FormDefinition(1, isDraft: false));
        var publication = Committing(form);

        // Act
        var record = () => publication.RecordActiveCommit(form, 1, unchanged: true);

        // Assert
        Assert.Throws<InvalidOperationException>(record);
        Assert.Null(publication.DefinitionId);
        Assert.Equal("committing", publication.Status);
    }

    [Fact]
    public void Fail_AfterCompletion_KeepsTheOutcome()
    {
        // Arrange
        var form = Form.Create(2, new FormCreateArgs(SampleData.TENANT_ID, "Form"));
        form.AddFormDefinition(FormDefinitionFactory.CreateForTesting(formId: 2, formDefinitionId: 18));
        var publication = Committing(form);
        publication.RecordActiveCommit(form, 1, unchanged: true);
        publication.Complete();

        // Act
        publication.Fail();

        // Assert
        Assert.Equal("completed", publication.Status);
        Assert.Null(publication.FailureReason);
    }

    [Fact]
    public void Constructor_DraftOfAnotherForm_Throws()
    {
        // Arrange
        var draft = FormDraft.ProjectLive(Form.Create(3, new FormCreateArgs(1, "Other form")));

        // Act
        var admit = () => new FormPublication(new(1, 2, Actor.System), draft, new PublicationOptions(null));

        // Assert
        Assert.Throws<ArgumentException>(admit);
    }

    [Theory]
    [InlineData("keep_none", FormPublication.PUBLISH)]
    [InlineData("keep_all", "dry-run")]
    public void Constructor_UnsupportedChoice_Throws(string partials, string mode)
    {
        // Arrange
        var draft = FormDraft.ProjectLive(Form.Create(2, new FormCreateArgs(1, "Form")));
        var options = new PublicationOptions(null) { Partials = partials, Mode = mode };

        // Act
        var admit = () => new FormPublication(new(1, 2, Actor.System), draft, options);

        // Assert
        Assert.Throws<ArgumentException>(admit);
    }

    [Fact]
    public void BeginCheck_AlreadyChecking_ThrowsWithoutMovingTheStage()
    {
        // Arrange
        var publication = AtScope((1, 2, "first"));
        publication.BeginCheck();

        // Act
        var again = () => publication.BeginCheck();

        // Assert
        Assert.Throws<InvalidOperationException>(again);
        Assert.Equal("checking", publication.Status);
    }

    [Fact]
    public void HasCheckedWarningConsent_NeverChecked_IsFalse()
    {
        // Arrange
        var publication = AtScope((1, 2, "first"));

        // Act
        var consent = publication.HasCheckedWarningConsent();

        // Assert
        Assert.False(consent);
    }

    [Fact]
    public void Publish_VersionThatIsNotAFreshPublishedVersionOfTheForm_Throws()
    {
        // Arrange
        var form = Form.Create(2, new FormCreateArgs(1, "Form"));
        var legacy = new FormDefinition(form.TenantId, false, "{}");

        // Act
        var publish = () => form.Publish(legacy);

        // Assert
        Assert.Throws<InvalidOperationException>(publish);
        Assert.Equal(1, form.Revision);
    }

    [Theory]
    [InlineData(PublicationErrors.BUSY, PublicationErrorCodes.BUSY)]
    [InlineData(PublicationErrors.CHECK_TIMED_OUT, PublicationErrorCodes.BUSY)]
    [InlineData(PublicationErrors.STATUS_BUSY, PublicationErrorCodes.BUSY)]
    [InlineData(PublicationErrors.UNCONFIRMED, PublicationErrorCodes.UNCONFIRMED)]
    [InlineData("Something else.", null)]
    public void CodeFor_FirstMessage_NamesTheClientAction(string message, string? expected)
    {
        // Act
        var code = PublicationErrors.CodeFor([message]);

        // Assert
        Assert.Equal(expected, code);
    }

    private static FormCheckFinding Info() => new("info", "info", "info", false, false, "Info", new());

    private static FormPublication Committing(Form form)
    {
        var publication = new FormPublication(new(form.TenantId, form.Id, new Actor("user", 7)), FormDraft.ProjectLive(form),
            new PublicationOptions("Ready"));
        publication.BeginCheck();
        publication.FinishCheck(publication.WithReviewTokens(new("0", publication.ContentHash, "pass", []), _signingKey));
        return publication;
    }

    private static FormPublication CheckReviewedProofAt((long Tenant, long Form, string Baseline) scope)
    {
        var review = AtScope((1, 2, "first"));
        var findings = new FormCheckReport("0", review.ContentHash, "warn",
            [new("key", "code", "warning", false, true, "Finding", new(), JsonSerializer.SerializeToElement(new { a = 1, b = 2 }))]);
        var finding = Assert.Single(review.WithReviewTokens(findings, _signingKey).Findings);
        var publication = AtScope(scope, proof: new(finding.Key, finding.ReviewToken!));
        var reordered = finding with { Data = JsonSerializer.SerializeToElement(new { b = 2, a = 1 }) };
        publication.BeginCheck();
        publication.FinishCheck(publication.WithReviewTokens(findings with { Findings = [reordered] }, _signingKey));
        return publication;
    }

    private static FormPublication AtScope((long Tenant, long Form, string Baseline) scope, string mode = FormPublication.PUBLISH,
        AcknowledgedFindingProof? proof = null)
    {
        var draft = FormDraft.ProjectLive(Form.Create(scope.Form, new FormCreateArgs(scope.Tenant, "Form")));
        return new(new(scope.Tenant, scope.Form, Actor.System), draft, new PublicationOptions(null)
        {
            Mode = mode,
            BaselineToken = scope.Baseline,
            AcknowledgedFindingProofs = proof is null ? null : [proof]
        });
    }
}
