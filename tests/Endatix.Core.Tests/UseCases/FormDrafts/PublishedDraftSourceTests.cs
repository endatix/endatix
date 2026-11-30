using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class PublishedDraftSourceTests
{
    [Fact]
    public async Task ReadPublishedSourceAsync_LegacyRepositoryPreservesPublishedDocumentAndOrdinal()
    {
        var ct = TestContext.Current.CancellationToken;
        var form = Form.Create(42, new FormCreateArgs(1, "Survey"));
        form.AddFormDefinition(FormDefinition.Create(17, 1, jsonData: """{"title":"Published"}"""));
        IFormDraftRepository store = Substitute.For<LegacyRepository>();
        store.FindReadableFormAsync(1, 42, ct).Returns(Result.Success(form));
        store.ActiveNumberAsync(form, ct).Returns(7);

        var source = await store.ReadPublishedSourceAsync(1, 42, ct);

        source.Value.Should().Be(new PublishedDraftSource("""{"title":"Published"}""", 7));
    }

    [Fact]
    public async Task ReadPublishedSourceAsync_LegacyRepositoryPreservesPendingUpgradeFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        IFormDraftRepository store = Substitute.For<LegacyRepository>();
        store.FindReadableFormAsync(1, 42, ct).Returns(Result<Form>.Unavailable("Pending upgrade."));

        var source = await store.ReadPublishedSourceAsync(1, 42, ct);

        source.Status.Should().Be(ResultStatus.Unavailable);
        source.Errors.Should().Equal("Pending upgrade.");
        await store.DidNotReceive().ActiveNumberAsync(Arg.Any<Form>(), ct);
    }

    // A pre-existing implementation supplies only the original repository methods.
    public abstract class LegacyRepository : IFormDraftRepository
    {
        public abstract Task<Result<Form>> FindReadableFormAsync(long tenantId, long formId, CancellationToken ct);
        public abstract Task<Result<DraftResponse>> ReadAsync(long tenantId, long formId, CancellationToken ct);
        public abstract Task<Result<DraftResponse>> WriteProjectedAsync((long Tenant, long Form) key, Func<Task<Result<DraftResponse>>> write, CancellationToken ct);
        public abstract Task<Result<DraftComparison>> ReadComparisonAsync(long tenantId, long formId, CancellationToken ct);
        public abstract Task<Form?> FindFormAsync(long tenantId, long formId, CancellationToken ct);
        public abstract Task<bool> IsUpgradePendingAsync(long formId, CancellationToken ct);
        public abstract Task<FormDraft?> FindHeadAsync(long formId, CancellationToken ct);
        public abstract Task<int?> ActiveNumberAsync(Form form, CancellationToken ct);
        public abstract Task<Actor?> LastActorAsync(long formId, long version, CancellationToken ct);
        public abstract Task<long> LatestSnapshotVersionAsync(long formId, long throughVersion, CancellationToken ct);
        public abstract Task<bool> SaveOrConcedeAsync(FormDraft head, IReadOnlyList<FormDraftOperation> rows, CancellationToken ct);
    }
}
