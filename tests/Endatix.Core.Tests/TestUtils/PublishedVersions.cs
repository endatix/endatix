using Endatix.Core.Entities;
using Endatix.Core.Versioning;

namespace Endatix.Core.Tests.TestUtils;

/// <summary>Versions as the publication commit makes them: numbered, frozen from a draft, insert-only.</summary>
internal static class PublishedVersions
{
    /// <summary>Publishes a saved version of <paramref name="form"/> and makes it live.</summary>
    internal static FormDefinition MakeLive(Form form, long id, string json = "{}")
    {
        var definition = FormDefinition.FromDraft(form, new(1, 1, json, CanonicalSurveyJson.PublishedHash(json)),
            new ContentVersionStamp(DateTime.UtcNow, null));
        form.Publish(definition);
        definition.Id = id;
        return definition;
    }
}
