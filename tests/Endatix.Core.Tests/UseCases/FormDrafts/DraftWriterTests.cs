using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FluentAssertions;
using NSubstitute;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class DraftWriterTests
{
    private const long TENANT = 1;
    private const long FORM = 42;

    [Fact]
    public async Task Append_ReadsTheLatestSnapshotOnceAndNoHistory()
    {
        // Arrange
        var head = FormDraft.For(TENANT, FORM, "{}");
        head.Replace("""{"title":"A"}""", DraftWrite.System(DateTime.UtcNow));
        var repo = Substitute.For<IFormDraftRepository>();
        repo.FindTargetAsync(TENANT, FORM, Arg.Any<CancellationToken>()).Returns(new DraftTarget(FORM, TENANT, null));
        repo.FindHeadAsync(Arg.Any<DraftTarget>(), Arg.Any<CancellationToken>()).Returns(head);
        repo.LatestSnapshotVersionAsync((TENANT, FORM), head.Version, Arg.Any<CancellationToken>()).Returns(head.Version);
        repo.SaveUnlessMovedAsync(head, Arg.Any<IReadOnlyList<FormDraftOperation>>(), Arg.Any<CancellationToken>()).Returns(true);
        var batch = new DraftJournalBatch("editor", ["{}", "{}"], """{"title":"B"}""", new string('f', 64));

        // Act
        var result = await Writer(repo).Handle(new AppendDraft(FORM, head.Version, batch), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.RecordsSinceSnapshot.Should().Be(2);
        await repo.Received(1).LatestSnapshotVersionAsync(Arg.Any<(long, long)>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await repo.DidNotReceive().ReadHistoryAsync(Arg.Any<FormDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Append_DeadlockVictimOnTheUnlockedSave_ReturnsRolledBack()
    {
        // Arrange
        var head = FormDraft.For(TENANT, FORM, "{}");
        head.Replace("""{"title":"A"}""", DraftWrite.System(DateTime.UtcNow));
        var repo = Substitute.For<IFormDraftRepository>();
        repo.FindTargetAsync(TENANT, FORM, Arg.Any<CancellationToken>()).Returns(new DraftTarget(FORM, TENANT, null));
        repo.FindHeadAsync(Arg.Any<DraftTarget>(), Arg.Any<CancellationToken>()).Returns(head);
        repo.SaveUnlessMovedAsync(head, Arg.Any<IReadOnlyList<FormDraftOperation>>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new DeadlockVictimException("deadlock"));
        var batch = new DraftJournalBatch("editor", ["{}"], """{"title":"B"}""", new string('f', 64));

        // Act
        var result = await Writer(repo).Handle(new AppendDraft(FORM, head.Version, batch), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unavailable);
        DraftErrors.CodeFor(result.Errors).Should().Be(DraftErrorCodes.WRITE_ROLLED_BACK);
    }

    [Fact]
    public void User_NamesTheAuthorWithTheUserKind()
    {
        // Act
        var user = Actor.User(7);

        // Assert
        user.Should().Be(new Actor("user", 7));
        Actor.System.Kind.Should().Be("system");
    }

    private static DraftWriter Writer(IFormDraftRepository repo)
    {
        var session = Substitute.For<IFormDraftSession>();
        session.Repository.Returns(repo);
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(TENANT);
        var actor = Substitute.For<IActorAccessor>();
        actor.Current.Returns(Actor.System);
        var clock = Substitute.For<IDateTimeProvider>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        return new DraftWriter(session, tenant, actor, clock);
    }
}
