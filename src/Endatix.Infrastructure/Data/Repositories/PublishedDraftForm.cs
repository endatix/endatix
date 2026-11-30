using Endatix.Core.Entities;
using Endatix.Infrastructure.Data.Config.AppEntities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

// Queue adoption runs at NumberFormDefinitions, before signing columns exist.
internal sealed record PublishedDraftForm(long Id, long TenantId, long Revision, long? ActiveDefinitionId, PublishedDraftDocument? Active)
{
    internal static IQueryable<PublishedDraftForm> Select(IQueryable<Form> forms) => forms.Select(f =>
        new PublishedDraftForm(f.Id, f.TenantId, f.Revision, f.ActiveDefinitionId,
            f.ActiveDefinition == null || f.ActiveDefinition.FormId != f.Id || f.ActiveDefinition.TenantId != f.TenantId
                ? null : new PublishedDraftDocument(f.ActiveDefinition.Id, f.ActiveDefinition.Number,
                f.ActiveDefinition.CreatedAt, f.ActiveDefinition.ModifiedAt, f.ActiveDefinition.JsonData,
                EF.Property<string?>(f.ActiveDefinition, FormDefinitionConfiguration.PUBLISHED_JSON_FIELD))));
}

internal sealed record PublishedDraftDocument(long Id, long? Number, DateTime CreatedAt, DateTime? ModifiedAt,
    string NativeJson, string? ExactJson)
{
    // Choose after materialization: the native JSON column and the exact text column have different SQL types.
    internal string Json => ExactJson ?? NativeJson;
    internal DateTime EditedAt => ModifiedAt ?? CreatedAt;
}
