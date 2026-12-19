using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FluentAssertions;
using MediatR;
using NSubstitute;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class CheckDraftHandlerTests
{
    private const long TENANT = 3;
    private const long FORM = 42;
    private readonly IFormDraftRepository _drafts = Substitute.For<IFormDraftRepository>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly ISender _sender = Substitute.For<ISender>();

    public CheckDraftHandlerTests() => _tenant.TenantId.Returns(TENANT);

    [Fact]
    public async Task Handle_ProjectedHead_ChecksTheDraftStageAndReturnsItsBaseline()
    {
        // Arrange
        var head = FormDraft.For(TENANT, FORM, """{"title":"Live"}""");
        Compare(head, activeDefinitionId: 7);
        CheckFormDefinition? sent = null;
        _sender.Send(Arg.Do<CheckFormDefinition>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new FormCheckReport("0", head.ContentHash, "pass", [])));

        // Act
        var result = await Handler().Handle(new CheckDraft(FORM), TestContext.Current.CancellationToken);

        // Assert
        result.Value.BaselineToken.Should().Be(head.BaselineFor(7)).And.NotBeNull();
        sent!.Stage.Should().Be(FormCheckStage.Draft);
        sent.Input.Should().Match<FormCheckInput>(i => i.TenantId == TENANT && i.FormId == FORM && i.DraftVersion == 0
            && i.ContentHash == head.ContentHash);
    }

    [Fact]
    public async Task Handle_StoredTextTheParserRefuses_BlocksWithoutRunningChecks()
    {
        // Arrange
        var head = FormDraft.For(TENANT, FORM, new string('[', 70) + new string(']', 70));
        Compare(head, activeDefinitionId: 7);

        // Act
        var result = await Handler().Handle(new CheckDraft(FORM), TestContext.Current.CancellationToken);

        // Assert
        result.Value.Outcome.Should().Be("block");
        result.Value.Findings.Should().ContainSingle().Which.Key.Should().Be("definition/invalid-shape:");
        result.Value.BaselineToken.Should().NotBeNull();
        await _sender.DidNotReceiveWithAnyArgs().Send(default(CheckFormDefinition)!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_MissingForm_ReturnsNotFound()
    {
        _drafts.ReadComparisonAsync(TENANT, FORM, Arg.Any<CancellationToken>()).Returns(Result.NotFound());

        var result = await Handler().Handle(new CheckDraft(FORM), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public async Task HandleDefinition_DraftStage_RunsDraftChecksOnlyAndMarksExportNamesUnchecked()
    {
        // Arrange
        var draft = Check("draft/warn", FormCheckStage.Draft, new FormCheckFinding("draft/warn:", "draft/warn", "warning", false, true, "w", new()));
        var publication = Check("publication/block", FormCheckStage.Publication,
            new FormCheckFinding("publication/block:", "publication/block", "error", true, false, "b", new()));
        var handler = new CheckFormDefinitionHandler([draft, publication]);
        var input = Input("""{"title":"a\u0000"}""");

        // Act
        var result = await handler.Handle(new CheckFormDefinition(input, FormCheckStage.Draft), TestContext.Current.CancellationToken);

        // Assert
        result.Value.Findings.Select(f => f.Key).Should().Equal("definition/nul-character:", "draft/warn:", "export/not-checked:");
        result.Value.Outcome.Should().Be("block");
        result.Value.DraftVersion.Should().Be("5");
        await publication.DidNotReceiveWithAnyArgs().RunAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task HandleDefinition_PublicationStage_RunsEveryCheckAndWarns()
    {
        var draft = Check("draft/warn", FormCheckStage.Draft, new FormCheckFinding("draft/warn:", "draft/warn", "warning", false, true, "w", new()));
        var publication = Check("publication/none", FormCheckStage.Publication);
        var handler = new CheckFormDefinitionHandler([draft, publication]);

        var result = await handler.Handle(new CheckFormDefinition(Input("{}"), FormCheckStage.Publication), TestContext.Current.CancellationToken);

        result.Value.Findings.Select(f => f.Key).Should().Equal("draft/warn:");
        result.Value.Outcome.Should().Be("warn");
        await publication.ReceivedWithAnyArgs(1).RunAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void EnsureRegistered_MissingRequiredCheck_NamesIt()
    {
        var present = Check("column/duplicate-key", FormCheckStage.Draft);
        RequiredFormDefinitionCheck[] required = [new("column/duplicate-key"), new("other/required")];

        var ensure = () => FormCheckRequirements.EnsureRegistered([present], required);

        ensure.Should().Throw<InvalidOperationException>().WithMessage("*other/required*")
            .Which.Message.Should().NotContain("column/duplicate-key");
        var satisfied = () => FormCheckRequirements.EnsureRegistered([present], required[..1]);
        satisfied.Should().NotThrow();
    }

    private CheckDraftHandler Handler() => new(_drafts, _tenant, _sender);

    private void Compare(FormDraft head, long activeDefinitionId) =>
        _drafts.ReadComparisonAsync(TENANT, FORM, Arg.Any<CancellationToken>())
            .Returns(new DraftComparison(head, new DraftLive(activeDefinitionId, 1, head.JsonData)));

    private static FormCheckInput Input(string json) =>
        new(TENANT, FORM, 5, "hash", JsonSerializer.Deserialize<JsonElement>(json));

    private static IFormDefinitionCheck Check(string code, FormCheckStage stage, params FormCheckFinding[] findings)
    {
        var check = Substitute.For<IFormDefinitionCheck>();
        check.Code.Returns(code);
        check.Stage.Returns(stage);
        check.RunAsync(Arg.Any<FormCheckInput>(), Arg.Any<CancellationToken>()).Returns(findings);
        return check;
    }
}
