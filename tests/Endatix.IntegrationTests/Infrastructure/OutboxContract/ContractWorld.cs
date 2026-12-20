using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Contracts;
using Endatix.Modules.Audience.Domain;
using Endatix.Modules.Audience.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>Seeds a contract host the way the app writes, so each change raises its outbox events.</summary>
internal static class ContractWorld
{
    private static long _nextMessageId = 9_300_000_000;

    /// <summary>A new tenant, form, active definition and completed submission; nothing is delivered.</summary>
    public static Task<SeededSubmission> SeedSubmissionAsync(this ContractHost host, CancellationToken ct) =>
        host.Host.SeedSubmissionAsync($"contract-{Guid.NewGuid():N}", ct);

    /// <summary>Gives the tenant these Slack and webhook settings in place of any it has.</summary>
    public static async Task SetTenantSettingsAsync(this ContractHost host, long tenantId, TenantSettingsSeed settings, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Set<TenantSettings>().IgnoreQueryFilters().Where(row => row.TenantId == tenantId).ExecuteDeleteAsync(ct);
        db.Set<TenantSettings>().Add(new TenantSettings(tenantId, slackSettingsJson: settings.Slack, webHookSettingsJson: settings.WebHooks));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A user of a new tenant, with an address of its own; returns the user's id and address.</summary>
    public static async Task<(long Id, string Email)> SeedUserAsync(this ContractHost host, bool emailConfirmed, CancellationToken ct)
    {
        var name = $"contract-{Guid.NewGuid():N}";
        var email = $"{name}@example.test";
        var seed = new IntegrationSeedBuilder(host.Services);
        var tenantId = await seed.SeedTenantAsync(name, cancellationToken: ct);
        await seed.SeedUserAsync(tenantId, email, email, emailConfirmed, cancellationToken: ct);
        using var scope = host.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var id = await identity.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync(ct);
        return (id, email);
    }

    /// <summary>Writes a message straight to the outbox, as the code that raises it would.</summary>
    public static Task InsertMessageAsync(this ContractHost host, ContractMessage message, CancellationToken ct) =>
        host.Host.InsertMessageAsync(
            new OutboxRow(Interlocked.Increment(ref _nextMessageId), message.EventType, message.TenantId, message.Payload), ct);

    public static async Task DeleteSubmissionAsync(this ContractHost host, long submissionId, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var submission = await db.Submissions.SingleAsync(item => item.Id == submissionId, ct);
        submission.Delete();
        await db.SaveChangesAsync(ct);
    }

    public static async Task DeleteFormAsync(this ContractHost host, long formId, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await db.Forms
            .Include(form => form.FormDefinitions)
            .ThenInclude(definition => definition.Submissions)
            .SingleAsync(form => form.Id == formId, ct);
        form.Delete();
        await db.SaveChangesAsync(ct);
    }

    public static async Task MarkAsTestAsync(this ContractHost host, long submissionId, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var submission = await db.Submissions.SingleAsync(item => item.Id == submissionId, ct);
        submission.MarkAsTest();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A person on the submission's form, with one property; returns the membership.</summary>
    public static async Task<long> SeedPersonAsync(this ContractHost host, SeededSubmission seeded, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var audience = scope.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        var normalizer = scope.ServiceProvider.GetRequiredService<IValueNormalizer>();
        audience.Properties.Add(new Property(new PropertyCreateArgs(
            seeded.TenantId, seeded.FormId, "City", AudienceDataTypeCodes.Text, SortOrder: 0)));
        var member = new Member(new MemberCreateArgs(
            seeded.TenantId, $"{Guid.NewGuid():N}@example.test", AudienceIdentifierKindCodes.Email, normalizer));
        audience.Members.Add(member);
        await audience.SaveChangesAsync(ct);
        var membership = new Membership(new MembershipCreateArgs(seeded.TenantId, seeded.FormId, member.Id, IsTest: false));
        audience.Memberships.Add(membership);
        await audience.SaveChangesAsync(ct);
        return membership.Id;
    }

    /// <summary>The person's link, claimed by the submission as a redeem leaves it.</summary>
    public static async Task SeedOpenedLinkAsync(this ContractHost host, SeededSubmission seeded, long membershipId, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var audience = scope.ServiceProvider.GetRequiredService<IAudienceDbContext>();
        var (link, _) = AudienceLink.Issue(seeded.TenantId, seeded.FormId, membershipId);
        audience.Links.Add(link);
        await audience.SaveChangesAsync(ct);
        await host.Host.Database.ExecuteAsync(
            $"""UPDATE audience."Links" SET "SubmissionId" = {seeded.SubmissionId}, "OpenedAt" = @now WHERE "Id" = {link.Id}""",
            new Dictionary<string, object> { ["@now"] = DateTime.UtcNow },
            ct);
    }
}

/// <summary>A tenant's Slack and webhook settings, as stored JSON.</summary>
internal sealed record TenantSettingsSeed(string? Slack, string? WebHooks);

/// <summary>An outbox message a scenario writes: its event type, the tenant on its row, and its payload.</summary>
internal sealed record ContractMessage(string EventType, long TenantId, string Payload);
