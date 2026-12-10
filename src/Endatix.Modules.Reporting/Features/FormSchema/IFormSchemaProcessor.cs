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
    /// Compiles the export schema for a reporting rebuild, as <see cref="ProcessAsync"/> does, and runs
    /// <see cref="SchemaCompileWork.InTransaction"/> in the same transaction once the schema is saved, telling it whether
    /// the form's flattened rows were cleared: a replace always clears them, and a compile without replace does too when
    /// it replaces on its own (a form with no real submissions). The work commits with the compile, and when it throws the
    /// compile rolls back, the row delete included.
    /// </summary>
    /// <param name="work">The form, the definition, whether to force a replace, and the work that commits with it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the schema was saved and the work ran, left as it was (the work did not run), or not found.</returns>
    /// <remarks>Internal: only the reporting rebuild calls it, so its shape may change.</remarks>
    internal Task<SchemaCompileOutcome> CompileForRebuildAsync(
        SchemaCompileWork work,
        CancellationToken cancellationToken = default);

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

/// <summary>A rebuild's compile of a form's schema from one definition, and work that commits with it.</summary>
/// <param name="TenantId">The ID of the tenant.</param>
/// <param name="FormId">The ID of the form.</param>
/// <param name="FormDefinitionId">The ID of the form definition.</param>
/// <param name="Replace">Force a replace, which clears the form's flattened rows.</param>
/// <param name="InTransaction">Runs in the compile's transaction once the schema is saved; told whether rows were cleared.</param>
internal sealed record SchemaCompileWork(
    long TenantId,
    long FormId,
    long FormDefinitionId,
    bool Replace,
    Func<bool, CancellationToken, Task> InTransaction);

/// <summary>What a rebuild's compile did.</summary>
internal enum SchemaCompileOutcome
{
    /// <summary>The definition was not found; nothing was compiled.</summary>
    DefinitionNotFound,

    /// <summary>The schema was already current and was left as it was; no rows were cleared and the work did not run.</summary>
    LeftAsItIs,

    /// <summary>The schema was saved and the work ran in its transaction.</summary>
    Saved,
}
