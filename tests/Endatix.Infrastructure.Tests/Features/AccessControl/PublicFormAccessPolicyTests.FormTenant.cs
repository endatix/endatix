using Endatix.Core.Authorization.Access;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Microsoft.Extensions.Caching.Hybrid;

namespace Endatix.Infrastructure.Tests.Features.AccessControl;

/// <summary>
/// A private form of another tenant answers a signed-in caller like a missing form, an admin of their own tenant
/// included, and still asks a caller who is not signed in to sign in.
/// </summary>
public partial class PublicFormAccessPolicyTests
{
    private const long FormOfOtherTenantId = 1L;
    private const long OtherTenantId = 2L;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAccessDataAsync_PrivateFormOfAnotherTenant_ReturnsNotFound(bool limitOnePerUser)
    {
        // Arrange
        var context = new PublicFormAccessContext(FormOfOtherTenantId);
        SetupRoutingMetadata(new FormProjections.FormAccessRoutingDto(IsPublic: false, limitOnePerUser, FormOfOtherTenantId)
        {
            TenantId = OtherTenantId,
        });
        SetupAdminUser();

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateFormOfAnotherTenant_StillAsksAnAnonymousCallerToSignIn()
    {
        // Arrange
        var context = new PublicFormAccessContext(FormOfOtherTenantId);
        SetupRoutingMetadata(new FormProjections.FormAccessRoutingDto(IsPublic: false, LimitOnePerUser: false, FormOfOtherTenantId)
        {
            TenantId = OtherTenantId,
        });
        SetupAnonymousUser();

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task GetAccessDataAsync_SubmissionTokenOnPrivateFormOfAnotherTenant_ReturnsNotFoundWithoutResolvingIt()
    {
        // Arrange
        var context = new PublicFormAccessContext(FormOfOtherTenantId, "submission-token", SubmissionTokenType.SubmissionToken);
        SetupRoutingMetadata(new FormProjections.FormAccessRoutingDto(IsPublic: false, LimitOnePerUser: false, FormOfOtherTenantId)
        {
            TenantId = OtherTenantId,
        });
        SetupAdminUser();

        // Act
        var result = await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        await _tokenService.DidNotReceive().ResolveTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAccessDataAsync_PrivateFormOfAnotherTenant_CachesNoGrant()
    {
        // Arrange
        var context = new PublicFormAccessContext(FormOfOtherTenantId);
        SetupRoutingMetadata(new FormProjections.FormAccessRoutingDto(IsPublic: false, LimitOnePerUser: false, FormOfOtherTenantId)
        {
            TenantId = OtherTenantId,
        });
        SetupAdminUser();

        // Act
        await _policy.GetAccessData(context, TestContext.Current.CancellationToken);

        // Assert: the routing data is the only entry asked for; no grant key such as "ac:form:1:user:admin".
        _cache.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<string>())
            .Where(key => key.StartsWith("ac:", StringComparison.Ordinal))
            .Should().BeEmpty();
        _cache.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<string>())
            .Should().Contain($"meta:form:access_routing:v2:{FormOfOtherTenantId}");
    }

    private void SetupRoutingMetadata(FormProjections.FormAccessRoutingDto metadata) =>
        _cache
            .GetOrCreateAsync<FormProjections.FormAccessRoutingDto>(
                Arg.Is<string>($"meta:form:access_routing:v2:{metadata.Id}"),
                Arg.Any<Func<CancellationToken, ValueTask<FormProjections.FormAccessRoutingDto>>>(),
                Arg.Any<HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<FormProjections.FormAccessRoutingDto>(metadata));
}
