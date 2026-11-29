using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationAttempt(ILogger<PublicationAttempt> logger)
{
    internal bool HasRunEffects { get; private set; }
    internal void PreventReplay() => HasRunEffects = true;

    internal async Task<Result<FormCheckReport?>> RunLegacyCheckAsync(FormPublication publication,
        Func<FormPublication, CancellationToken, Task<Result<FormCheckReport?>>> check, CancellationToken ct)
    {
        try
        {
            return await check(publication, ct);
        }
        catch (Exception error) when (HasRunEffects && !ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not check the proposed definition for form {FormId}", publication.FormId);
            return Result.Unavailable("The publication check could not finish.");
        }
    }
}
