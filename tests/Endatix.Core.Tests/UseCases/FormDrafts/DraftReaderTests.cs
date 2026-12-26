using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FluentAssertions;
using NSubstitute;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class DraftReaderTests
{
    private const long TENANT = 3;
    private const long FORM = 42;
    private readonly IFormDraftRepository _drafts = Substitute.For<IFormDraftRepository>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();

    public DraftReaderTests() => _tenant.TenantId.Returns(TENANT);

    [Fact]
    public async Task Handle_ReadDraftDiff_ComparesTheCurrentTenantsForm()
    {
        // Arrange
        var head = FormDraft.For(TENANT, FORM, """{"title":"Live"}""");
        head.Replace("""{"title":"Draft"}""", DraftWrite.System(DateTime.UtcNow));
        var live = new DraftLive(7, 1, """{"title":"Live"}""");
        _drafts.ReadComparisonAsync(TENANT, FORM, Arg.Any<CancellationToken>()).Returns(new DraftComparison(head, live));
        var reader = new DraftReader(_drafts, _tenant, Substitute.For<IUserNameReader>());

        // Act
        var result = await reader.Handle(new ReadDraftDiff(FORM), TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Version.Should().Be(head.Version);
        result.Value.Changes.Should().ContainSingle().Which.Path.Should().Be("/title");
    }

    [Fact]
    public async Task Handle_ReadDraftDiffBusy_KeepsTheStatusAndErrorCode()
    {
        // Arrange
        _drafts.ReadComparisonAsync(TENANT, FORM, Arg.Any<CancellationToken>())
            .Returns(Result<DraftComparison>.Unavailable(DraftErrors.BUSY));
        var reader = new DraftReader(_drafts, _tenant, Substitute.For<IUserNameReader>());

        // Act
        var result = await reader.Handle(new ReadDraftDiff(FORM), TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Unavailable);
        DraftErrors.CodeFor(result.Errors).Should().Be(DraftErrorCodes.BUSY);
    }

    [Fact]
    public async Task Handle_ReadDraftDiffMissingForm_ReturnsNotFound()
    {
        // Arrange
        _drafts.ReadComparisonAsync(TENANT, FORM, Arg.Any<CancellationToken>()).Returns(Result<DraftComparison>.NotFound());
        var reader = new DraftReader(_drafts, _tenant, Substitute.For<IUserNameReader>());

        // Act
        var result = await reader.Handle(new ReadDraftDiff(FORM), TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
    }
}
