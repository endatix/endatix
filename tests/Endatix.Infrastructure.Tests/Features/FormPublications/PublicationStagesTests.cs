using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.Infrastructure.Features.Submissions;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Features.FormPublications;

public sealed class PublicationStagesTests
{
    [Fact]
    public async Task RunAsync_CheckPhaseWithoutTheDefinitionChecks_IsUnavailableAndRunsNoOtherStage()
    {
        // Arrange
        var extra = Substitute.For<IFormPublicationStage>();
        extra.Phase.Returns(PublicationPhase.BeforeCommit);
        var stages = new PublicationStages([extra], new PublicationAttempt(), Options.Create(new SubmissionAccessTokenOptions()));
        var publication = new FormPublication(new(1, 2, Actor.System), FormDraft.ProjectLive(Form.Create(2, new FormCreateArgs(1, "Form"))),
            new PublicationOptions(null));

        // Act
        var result = await stages.RunAsync(publication, PublicationPhase.BeforeCommit, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Unavailable);
        await extra.DidNotReceiveWithAnyArgs().RunAsync(default!, TestContext.Current.CancellationToken);
    }
}
