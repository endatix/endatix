using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data.Repositories;

namespace Endatix.Infrastructure.Tests.Data;

public sealed class DraftReceiptAttemptsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExecuteAsync_ContentionThenConcession_ReconcilesWithoutAnotherWrite(int abortedTransactions)
    {
        var stale = Result<DraftResponse>.Conflict("Draft changed.");
        var receipt = Result.Success(new DraftResponse(2, "{}", "hash", null, true, null, null, 0) { Outcome = "saved" });
        var attempts = new Queue<Result<DraftResponse>?>(Enumerable.Repeat<Result<DraftResponse>?>(null, abortedTransactions).Append(stale));
        var result = await DraftReceiptAttempts.ExecuteAsync(() => Task.FromResult(attempts.Dequeue()), missing =>
        {
            missing.Should().BeSameAs(stale);
            return Task.FromResult<Result<DraftResponse>?>(receipt);
        });
        result.Should().BeSameAs(receipt);
        attempts.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_PersistentReconciliationContention_ReturnsUnavailableWithoutWritingAgain()
    {
        var writes = 0;
        var reads = 0;
        var result = await DraftReceiptAttempts.ExecuteAsync(() =>
        {
            writes++;
            return Task.FromResult<Result<DraftResponse>?>(Result<DraftResponse>.Conflict());
        }, _ =>
        {
            reads++;
            return Task.FromResult<Result<DraftResponse>?>(null);
        });
        result.Status.Should().Be(ResultStatus.Unavailable);
        writes.Should().Be(1);
        reads.Should().Be(3);
    }
}
