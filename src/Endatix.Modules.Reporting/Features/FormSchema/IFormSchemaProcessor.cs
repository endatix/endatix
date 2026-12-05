namespace Endatix.Modules.Reporting.Features.FormSchema;

/// <summary>
/// Compiles and persists the export schema for a form definition (outbox worker entry point).
/// </summary>
public interface IFormSchemaProcessor
{
    /// <summary>
    /// Compiles and persists the export schema for a form definition, after the definition changed.
    /// </summary>
    /// <remarks>
    /// A definition older than the schema only adds the columns the schema lacks, and only when the form has real
    /// submissions, unless <paramref name="replace"/> is set. Without real submissions the newer definition's rebuild
    /// replaced the schema, and merging the older one would bring back what it removed.
    /// </remarks>
    /// <param name="tenantId">The ID of the tenant.</param>
    /// <param name="formId">The ID of the form.</param>
    /// <param name="formDefinitionId">The ID of the form definition.</param>
    /// <param name="replace">
    /// When <c>true</c>, always replace the schema and clear flattened rows even if real submissions exist.
    /// When <c>false</c> (default), replace only when the form has no real submissions; otherwise merge.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    Task ProcessAsync(
        long tenantId,
        long formId,
        long formDefinitionId,
        bool replace = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the export schema and clears the flattened rows, as <see cref="ProcessAsync"/> with replace does, and
    /// runs <see cref="SchemaReplace.InTransaction"/> in the same transaction after the rows are cleared: it commits with the
    /// replace, and when it throws the replace rolls back, the rows included.
    /// </summary>
    /// <param name="replace">The form, the definition, and the work that must commit with the replace.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the work ran; false when the definition was not found, so nothing was replaced.</returns>
    /// <remarks>Internal: only the reporting rebuild calls it, so its shape may change.</remarks>
    internal Task<bool> ReplaceAsync(SchemaReplace replace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the export schema hold a definition's columns, before a submission made on it is flattened.
    /// </summary>
    /// <remarks>
    /// Compiles only when the schema is older than the definition or lacks one of its columns, and then never drops
    /// the columns of a newer definition.
    /// </remarks>
    /// <param name="tenantId">The ID of the tenant.</param>
    /// <param name="formId">The ID of the form.</param>
    /// <param name="formDefinitionId">The ID of the definition the submission was made on.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task IncludeDefinitionAsync(
        long tenantId,
        long formId,
        long formDefinitionId,
        CancellationToken cancellationToken = default);
}

/// <summary>A forced replace of a form's schema from one definition, and work that commits with it.</summary>
/// <param name="TenantId">The ID of the tenant.</param>
/// <param name="FormId">The ID of the form.</param>
/// <param name="FormDefinitionId">The ID of the form definition.</param>
/// <param name="InTransaction">Runs in the replace's transaction, after the rows are cleared.</param>
internal sealed record SchemaReplace(
    long TenantId,
    long FormId,
    long FormDefinitionId,
    Func<CancellationToken, Task> InTransaction);
