using System.Net.Http.Json;
using System.Text.Json;

namespace Endatix.IntegrationTests.Infrastructure;

/// <summary>Opens a new form to responses: a form takes none before its first publish.</summary>
internal static class FormPublishing
{
    /// <summary>
    /// Publishes the live version as it is, through the definition route. It needs no publication host and adds no
    /// version, so a test that is not about publishing gets the form it created, open.
    /// </summary>
    /// <param name="editor">A client that may edit the form.</param>
    /// <param name="form">The form's path, <c>/api/forms/{id}</c>.</param>
    /// <param name="cancellationToken">The test's token.</param>
    public static async Task PublishInPlaceAsync(this HttpClient editor, string form, CancellationToken cancellationToken)
    {
        using var published = await editor.PatchAsJsonAsync($"{form}/definition", new { isDraft = false }, cancellationToken);
        Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>Publishes the form that <paramref name="created"/>, the answer of <c>POST /api/forms</c>, names.</summary>
    /// <remarks>The answer can be read again afterwards: the client buffered it.</remarks>
    public static async Task PublishInPlaceAsync(this HttpClient editor, HttpResponseMessage created, CancellationToken cancellationToken)
    {
        using var form = JsonDocument.Parse(await created.Content.ReadAsStringAsync(cancellationToken));
        await editor.PublishInPlaceAsync($"/api/forms/{form.RootElement.GetProperty("id").GetString()}", cancellationToken);
    }
}
