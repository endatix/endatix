using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FluentAssertions;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class DraftReceiptTests
{
    private readonly Guid _key = Guid.NewGuid();
    private readonly DraftResponse _response = new(2, "{}", "hash", null, true, null, null, 0) { Outcome = "saved" };

    private DraftReceipt Record() =>
        DraftReceipt.Record(new(3, 4, 5), new(_key, 1, "ab", "{}"), _response);

    [Theory]
    [InlineData(1, "ab", "{} ")]
    [InlineData(1, "ba", "{}")]
    [InlineData(2, "ab", "{}")]
    [InlineData(1, null, "ab")]
    public void Replay_DifferentBinding_ReturnsConflict(long version, string? input, string candidate)
    {
        var replay = Record().Replay(new(_key, version, input, candidate));
        replay.Status.Should().Be(ResultStatus.Conflict);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData(null)]
    public void Replay_ExactInputWithOptionalCandidate_ReturnsAcknowledgement(string? candidate)
    {
        var replay = Record().Replay(new(_key, 1, "ab", candidate));
        replay.Value.Should().Be(_response);
    }

    [Fact]
    public void Replay_MaterializedVersionDoesNotBindAProjectedBaseline()
    {
        var request = new DraftReceiptRequest(_key, 1, "ab", "{}") { BaselineToken = new string('a', 64) };
        var receipt = DraftReceipt.Record(new(3, 4, 5), request, _response);

        receipt.ReviewedBaseline.Should().BeNull();
        receipt.Replay(request).Value.Should().Be(_response);
    }
}
