using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>
/// Saves of a form that report, rather than throw, a save that lost to a concurrent write of the same form. A form save
/// writes the row as it was read, its live definition included, so a stale one must not land.
/// </summary>
public static class FormRepositoryExtensions
{
    internal const string DELETED_MEANWHILE_MESSAGE = "Form not found.";

    internal const string CHANGED_MEANWHILE_MESSAGE = "The form changed while it was being saved. Read it again and retry.";

    /// <summary>Saves <paramref name="form"/> as read and changed.</summary>
    /// <returns>
    /// Success; <see cref="ResultStatus.NotFound"/> when the form was deleted since it was read; or
    /// <see cref="ResultStatus.Conflict"/> when another writer saved it.
    /// </returns>
    /// <remarks>A refused save only says that the row moved, so the form is looked up again to tell the two apart.</remarks>
    public static async Task<Result> TryUpdateAsync(this IRepository<Form> forms, Form form, CancellationToken cancellationToken)
    {
        try
        {
            await forms.UpdateAsync(form, cancellationToken);
            return Result.Success();
        }
        catch (FormChangedException)
        {
            return await forms.AnyAsync(new FormSpecifications.ByIdReadOnly(form.Id), cancellationToken)
                ? Result.Conflict(CHANGED_MEANWHILE_MESSAGE)
                : Result.NotFound(DELETED_MEANWHILE_MESSAGE);
        }
    }

    /// <summary>Saves <paramref name="definition"/> on its own, as read and changed.</summary>
    /// <returns>Success, or <see cref="ResultStatus.Conflict"/> when a publication replaced or published it since it was read.</returns>
    internal static async Task<Result> TryUpdateAsync(this IRepository<FormDefinition> definitions, FormDefinition definition,
        CancellationToken cancellationToken)
    {
        try
        {
            await definitions.UpdateAsync(definition, cancellationToken);
            return Result.Success();
        }
        catch (FormChangedException)
        {
            return Result.Conflict(CHANGED_MEANWHILE_MESSAGE);
        }
    }

    /// <summary>After a successful save, runs <paramref name="afterSave"/> and answers <paramref name="saved"/>; after a
    /// refused one, answers its error.</summary>
    internal static async Task<Result<T>> ThenAsync<T>(this Task<Result> save, Func<Task> afterSave, Result<T> saved)
    {
        var result = await save;
        if (!result.IsSuccess)
        {
            return result.ToErrorResult<T>();
        }
        await afterSave();
        return saved;
    }
}
