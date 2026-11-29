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
    [InlineData("warning", true, "committing")]
    [InlineData("info", false, "committing")]
    public void FinishCheck_UsesFrozenAcknowledgementsAndNeverWaivesBlockers(string severity, bool acknowledged, string status)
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
}
