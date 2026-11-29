using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Tests.UseCases.TenantSettings;

public sealed class DraftReviewPolicyTests
{
    [Theory]
    [InlineData(null, ResultStatus.Ok)]
    [InlineData("suggest", ResultStatus.Ok)]
    [InlineData("read-only", ResultStatus.Forbidden)]
    [InlineData("auto", ResultStatus.Unavailable)]
    public void Resolve_ForKnownTenant_DoesNotGrantAutomaticEdits(string? mode, ResultStatus expected) =>
        Assert.Equal(expected, DraftReviewPolicy.ForKnownTenant(mode).Status);
}
