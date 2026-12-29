using Ardalis.Specification.EntityFrameworkCore;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.HubGuides;

/// <summary>Reads which first steps the caller's organization has done, leaving out those the caller may not do.</summary>
internal sealed class FirstStepsReader(
    AppDbContext db,
    AppIdentityDbContext identityDb,
    ITenantContext tenant,
    ICurrentUserAuthorizationService authorization)
{
    /// <summary>The steps in order, or null for a caller without an organization.</summary>
    public async Task<IReadOnlyList<HubGuideItem>?> ReadAsync(long userId, CancellationToken cancellationToken)
    {
        // Without an organization the tenant filter is off, so these queries would read everybody's forms.
        if (tenant.TenantId <= 0)
        {
            return null;
        }

        (string[] Needs, Func<Task<HubGuideItem>> Read)[] steps =
        [
            ([Actions.Forms.Create], async () => new(HubGuideStep.CreateForm, await OwnForms.AnyAsync(cancellationToken))),
            ([Actions.Forms.Publish], async () => new(HubGuideStep.PublishForm, await PublishedForms.AnyAsync(cancellationToken))),
            ([Actions.Submissions.CreateOnBehalf, Actions.Forms.Test], async () =>
                new(HubGuideStep.AddResponse, await HasResponseAsync(cancellationToken), await NewestOpenFormAsync(cancellationToken))),
            ([Actions.Tenant.InviteUsers], async () =>
                new(HubGuideStep.InviteTeammate, await HasTeammateAsync(userId, cancellationToken))),
        ];

        var allowed = await AllowedAsync(cancellationToken);
        List<HubGuideItem> items = [];
        foreach (var (_, read) in steps.Where(step => Array.TrueForAll(step.Needs, allowed)))
        {
            items.Add(await read());
        }

        return items;
    }

    private IQueryable<FormDefinition> Samples => db.FormDefinitions.WithSpecification(new SampleVersionSpec());

    private IQueryable<Form> OwnForms =>
        db.Forms.Where(form => form.TenantId == tenant.TenantId && !Samples.Any(version => version.Id == form.ActiveDefinitionId));

    private IQueryable<Form> PublishedForms
    {
        get
        {
            var neverPublished = db.FormDefinitions.WithSpecification(new NeverPublishedSpec());
            return OwnForms.Where(form =>
                form.ActiveDefinitionId != null && !neverPublished.Any(version => version.Id == form.ActiveDefinitionId));
        }
    }

    // A changed sample form keeps its seeded responses on the sample version, which is left out here. An edit in place
    // clears that version's mark, so its responses then count: nothing else tells them apart.
    // It starts from the responses: asked form by form, SQL Server scans every response once per form.
    private Task<bool> HasResponseAsync(CancellationToken cancellationToken) =>
        db.Submissions.AnyAsync(
            response =>
                response.TenantId == tenant.TenantId &&
                response.IsComplete &&
                !Samples.Any(version => version.Id == response.FormDefinitionId) &&
                PublishedForms.Any(form => form.Id == response.FormId),
            cancellationToken);

    private Task<long?> NewestOpenFormAsync(CancellationToken cancellationToken) =>
        OwnForms
            .Where(Form.TakesResponsesRule)
            .OrderByDescending(form => form.CreatedAt)
            .ThenByDescending(form => form.Id)
            .Select(form => (long?)form.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // An external account exists only for someone who had Hub access when they signed in, so it is never just a
    // respondent's.
    private Task<bool> HasTeammateAsync(long userId, CancellationToken cancellationToken)
    {
        var respondent = SystemRole.Respondent.Name.ToUpperInvariant();
        var roles = identityDb.UserRoles.Join(
            identityDb.Roles,
            userRole => userRole.RoleId,
            role => role.Id,
            (userRole, role) => new { userRole.UserId, IsRespondent = role.NormalizedName == respondent });
        return identityDb.Users
            .Where(user => user.TenantId == tenant.TenantId && user.Id != userId)
            .AnyAsync(
                user => user.AuthProvider != AuthProviders.Endatix ||
                    !roles.Any(role => role.UserId == user.Id) ||
                    roles.Any(role => role.UserId == user.Id && !role.IsRespondent),
                cancellationToken);
    }

    private async Task<Predicate<string>> AllowedAsync(CancellationToken cancellationToken)
    {
        var data = await authorization.GetAuthorizationDataAsync(cancellationToken);
        // An empty list would tell the Hub that there is nothing to do, and it would put the checklist away for good.
        return data.IsSuccess
            ? data.Value.HasPermission
            : throw new InvalidOperationException("The caller's permissions could not be read.");
    }
}
