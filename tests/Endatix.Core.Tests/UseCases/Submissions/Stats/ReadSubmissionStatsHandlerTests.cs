using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Submissions.Stats;

namespace Endatix.Core.Tests.UseCases.Submissions.Stats;

public sealed class ReadSubmissionStatsHandlerTests
{
    private readonly IFormsRepository _forms = Substitute.For<IFormsRepository>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();

    [Fact]
    public async Task Handle_NoTenant_RefusesWithoutQueryingForms()
    {
        // Arrange
        var handler = new ReadSubmissionStatsHandler(_forms, _tenant);

        // Act
        var result = await handler.Handle(new ReadSubmissionStats(13), TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Forbidden);
        _forms.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, ResultStatus.NotFound)]
    [InlineData(true, ResultStatus.Ok)]
    public async Task Handle_TenantForm_ReturnsProjectedCountsOnlyWhenFound(bool exists, ResultStatus expected)
    {
        // Arrange
        _tenant.TenantId.Returns(10);
        var stats = new SubmissionStats(3, 1);
        _forms.FirstOrDefaultAsync(Arg.Any<SubmissionStatsSpec>(), Arg.Any<CancellationToken>())
            .Returns(exists ? stats : null);

        // Act
        var handler = new ReadSubmissionStatsHandler(_forms, _tenant);
        var result = await handler.Handle(new ReadSubmissionStats(13), TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(expected);
        if (exists)
        {
            result.Value.Incomplete.Should().Be(2);
        }
    }
}
