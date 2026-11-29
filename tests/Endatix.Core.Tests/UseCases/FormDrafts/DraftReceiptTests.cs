using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Infrastructure.Result;
using FluentAssertions;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class DraftReceiptTests
{
    [Theory]
    [InlineData(1, "ab", "{} ", false)]
    [InlineData(1, "ba", "{}", false)]
    [InlineData(2, "ab", "{}", false)]
    [InlineData(1, null, "ab", false)]
    [InlineData(1, "ab", "{}", true)]
    [InlineData(1, "ab", null, true)]
    public void Replay_MatchesReviewedInputAndOptionalCandidate(long version, string? input, string? candidate, bool matches)
    {
        // Arrange
        var key = Guid.NewGuid();
        var original = new DraftReceiptRequest(key, 1, "ab", "{}");
        var response = new DraftResponse(2, "{}", "hash", null, true, null, null, 0) { Outcome = "saved" };
        var receipt = DraftReceipt.Record(new DraftReceiptOwner(3, 4, 5), original, response);

        // Act
        var replay = receipt.Replay(new DraftReceiptRequest(key, version, input, candidate));

        // Assert
        replay.Status.Should().Be(matches ? ResultStatus.Ok : ResultStatus.Conflict);
        if (matches) replay.Value.Should().Be(response);
    }
}
