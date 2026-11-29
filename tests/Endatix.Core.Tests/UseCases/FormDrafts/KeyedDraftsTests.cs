using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FluentAssertions;
using MediatR;
using NSubstitute;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class KeyedDraftsTests
{
    [Theory]
    [InlineData(0, 123L)]
    [InlineData(17, null)]
    public async Task Handle_UnresolvedOwnership_RefusesSaveAndRecoveryWithoutReceiptAccess(long tenantId, long? localUser)
    {
        // Arrange
        var store = Substitute.For<IDraftReceiptStore>();
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        var actor = Substitute.For<IActorAccessor>();
        actor.Current.Returns(new Actor("user", localUser));
        var handler = new KeyedDrafts(store, tenant, actor, Substitute.For<ISender>());
        var input = new DraftReceiptRequest(Guid.NewGuid(), 0, null, "{}");

        // Act
        var write = await handler.Handle(new KeyedReplaceDraft(12, input), TestContext.Current.CancellationToken);
        var recovery = await handler.Handle(new RecoverDraftReceipt(12, input), TestContext.Current.CancellationToken);

        // Assert
        write.Status.Should().Be(ResultStatus.Forbidden);
        recovery.Status.Should().Be(ResultStatus.Forbidden);
        store.ReceivedCalls().Should().BeEmpty();
    }
}
