namespace Endatix.Infrastructure.Email;

/// <summary>
/// Thrown when an email names a stored template that does not exist.
/// </summary>
/// <param name="templateId">The template the email named.</param>
public sealed class EmailTemplateNotFoundException(string templateId)
    : InvalidOperationException($"Email template '{templateId}' not found in database")
{
    /// <summary>
    /// The template the email named.
    /// </summary>
    public string TemplateId { get; } = templateId;
}
