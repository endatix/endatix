using Endatix.Core.Entities;
using Endatix.Infrastructure.Data.Repositories;

namespace Endatix.Infrastructure.Tests.Data.Repositories;

public sealed class LiveVersionNumberTests
{
    private const long TENANT_ID = 1;

    [Fact]
    public async Task ShownAsync_NeverPublished_HasNoNumberAndReadsNothing()
    {
        // Arrange
        var created = FormDefinition.NeverPublished(TENANT_ID, "{}");

        // Act: without a context, a query would throw.
        var number = await LiveVersionNumber.ShownAsync(null!, created, TestContext.Current.CancellationToken);

        // Assert
        number.Should().BeNull();
    }

    [Fact]
    public void IsNeverPublished_PublishedInPlace_IsFalse()
    {
        // Arrange
        var live = FormDefinition.NeverPublished(TENANT_ID, "{}");
        live.UpdateDraftStatus(false);

        // Act
        var isNeverPublished = LiveVersionNumber.IsNeverPublished(live);

        // Assert
        isNeverPublished.Should().BeFalse();
    }
}
