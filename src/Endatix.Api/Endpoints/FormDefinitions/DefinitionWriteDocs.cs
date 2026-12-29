namespace Endatix.Api.Endpoints.FormDefinitions;

/// <summary>What the API reference says about publishing through the definition write routes.</summary>
internal static class DefinitionWriteDocs
{
    private const string DEPRECATED =
        "It then needs the forms.publish permission. Publishing through this route is deprecated and will be removed in a later version: " +
        "save the draft with PUT forms/{formId}/draft and publish it with POST forms/{formId}/publications.";

    public const string CREATE_PUBLISHES = "The call publishes when isDraft is false, or when the form has no live version yet. " + DEPRECATED;

    public const string EDIT_PUBLISHES = "The call publishes when it sets isDraft to false on a draft, or changes a published version. " + DEPRECATED;

    public const string FORBIDDEN = "The forms.edit permission is required, and forms.publish as well when the call publishes.";
}
