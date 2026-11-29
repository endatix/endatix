using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public class WebHookManagementAccessTests
{
    [Theory]
    [InlineData(Actions.Forms.View, null)]
    [InlineData(Actions.Tenant.ManageSettings, 17L)]
    public async Task WrongOwnerPermission_DeniesSubscriptionReadsAndChangesBeforeStorage(string permission, long? formId)
    {
        using var db = AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();
        var authorization = Substitute.For<ICurrentUserAuthorizationService>();
        var ct = TestContext.Current.CancellationToken;
        authorization.GetAuthorizationDataAsync(ct).Returns(Result.Success(
            AuthorizationData.ForAuthenticatedUser("11", 2, [], [permission])));
        var subscriptions = new WebHookSubscriptions(db, authorization);
        var change = Endatix.Core.Entities.WebHookSubscription.Remove("form_created", new string('a', 64)).Value;

        (await subscriptions.ListAsync(formId, ct)).Status.Should().Be(ResultStatus.Forbidden);
        (await subscriptions.ChangeAsync(formId, change, ct)).Status.Should().Be(ResultStatus.Forbidden);
    }

    [Theory]
    [InlineData(Actions.Forms.Edit, null)]
    [InlineData(Actions.Access.Hub, null)]
    [InlineData(Actions.Access.Hub, 17L)]
    public async Task MissingPermission_DeniesEnrollmentAndHistoryBeforeStorageAccess(string permission, long? formId)
    {
        using var db = AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();
        var authorization = Substitute.For<ICurrentUserAuthorizationService>();
        var ct = TestContext.Current.CancellationToken;
        authorization.GetAuthorizationDataAsync(ct).Returns(Result.Success(
            AuthorizationData.ForAuthenticatedUser("11", 2, [], [permission])));
        var manager = new WebHookDestinationManagement(db, authorization, new EphemeralDataProtectionProvider(), TimeProvider.System);
        var target = new DestinationSelector(WebHookEndpointKey.Of("https://synthetic.example/test"), formId);

        (await manager.HistoryAsync(target, ct)).Status.Should().Be(ResultStatus.Forbidden);
        (await manager.EnrollAsync(target, "synthetic", ct)).Status.Should().Be(ResultStatus.Forbidden);
    }
}
