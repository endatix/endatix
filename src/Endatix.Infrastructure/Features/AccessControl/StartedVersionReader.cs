using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <summary>
/// The version an open response was started on. Read from the database each time, never cached: a response that ends,
/// expires or is deleted closes its version on the next read, although the form access token lives on.
/// </summary>
internal sealed class StartedVersionReader(
    IRepository<Submission> submissionRepository,
    IRepository<TenantSettings> tenantSettingsRepository,
    IDateTimeProvider dateTimeProvider)
{
    /// <summary><see langword="null"/> when the token names no open response of its form and tenant.</summary>
    public async Task<FormDefinitionProjections.FormDefinitionVersionDto?> ReadAsync(FormAccessTokenClaims token, CancellationToken cancellationToken)
    {
        if (token.Response is not { } response)
        {
            return null;
        }

        var started = await submissionRepository.SingleOrDefaultAsync(
            new StartedVersionSpec(response.SubmissionId, token.FormId, token.TenantId),
            cancellationToken);
        if (started is null || (response.LinkEndsAtUtc ?? started.TokenExpiresAt) <= dateTimeProvider.UtcNow.UtcDateTime)
        {
            return null;
        }

        return !started.HasEnded || await StaysOpenAfterEndAsync(token.TenantId, cancellationToken)
            ? new FormDefinitionProjections.FormDefinitionVersionDto(started.DefinitionId, started.Version)
            : null;
    }

    private async Task<bool> StaysOpenAfterEndAsync(long tenantId, CancellationToken cancellationToken)
    {
        var settings = await tenantSettingsRepository.FirstOrDefaultAsync(new TenantSettingsByTenantIdSpec(tenantId), cancellationToken);
        return settings?.IsSubmissionTokenValidAfterCompletion == true;
    }
}
