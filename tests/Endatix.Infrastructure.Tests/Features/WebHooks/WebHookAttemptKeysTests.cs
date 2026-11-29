using System.Security.Cryptography;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class WebHookAttemptKeysTests
{
    private const string Url = "https://synthetic.example/signed";
    private static readonly string Key = WebHookEndpointKey.Of(Url);
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private readonly WebHookKeyProtection _protection = new(new EphemeralDataProtectionProvider());
    private readonly TenantSettings _tenant = new(19);
    private readonly Guid _generation;

    public WebHookAttemptKeysTests()
    {
        var settings = new WebHookConfiguration();
        settings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = Url }] };
        _tenant.UpdateWebHookSettings(settings);
        _generation = _tenant.WebHookSigning.Find(Key)!.Generation;
    }

    [Fact]
    public async Task KeysAsync_GraceExpires_EachAttemptGetsOnlyCurrentlyValidKeys()
    {
        using var db = AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();
        var store = new WebHookAttemptStore(Reader(), _protection, db);
        var first = RandomNumberGenerator.GetBytes(32);
        var second = RandomNumberGenerator.GetBytes(32);
        Rotate(first, _tenant.TenantId);
        Rotate(second, _tenant.TenantId);
        var attempt = Attempt();
        var ct = TestContext.Current.CancellationToken;

        var during = await store.KeysAsync(attempt, Now.AddMinutes(59), ct);
        var expired = await store.KeysAsync(attempt, Now.AddHours(1), ct);

        during.Should().HaveCount(2);
        during[0].Should().Equal(second);
        during[1].Should().Equal(first);
        expired.Should().ContainSingle().Which.Should().Equal(second);
    }

    [Fact]
    public async Task KeysAsync_EncryptedKeyBelongsToAnotherTenant_CannotUseIt()
    {
        using var db = AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();
        var store = new WebHookAttemptStore(Reader(), _protection, db);
        Rotate(RandomNumberGenerator.GetBytes(32), _tenant.TenantId + 1);
        var keys = () => store.KeysAsync(Attempt(), Now, TestContext.Current.CancellationToken);
        await keys.Should().ThrowAsync<CryptographicException>();
    }

    private void Rotate(byte[] bytes, long tenantId)
    {
        var protector = _protection.For(tenantId, new(Key, null), _generation);
        _tenant.UpdateWebHookSigning(Key, protector.Protect(Convert.ToBase64String(bytes)), Now);
    }

    private WebHookAttempt Attempt() => new(new(new(_tenant.TenantId, "form_created", null), null, Key, _generation), 42);

    private WebHookEventConfigReader Reader()
    {
        var tenants = Substitute.For<IRepository<TenantSettings>>();
        tenants.FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>()).Returns(_tenant);
        return new(Substitute.For<IRepository<Form>>(), tenants, NullLogger<WebHookEventConfigReader>.Instance);
    }
}
