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
    public static Task<Result> TryUpdateAsync(this IRepository<Form> forms, Form form, CancellationToken cancellationToken) =>
        SaveAsync(forms, form, () => forms.UpdateAsync(form, cancellationToken), cancellationToken);

    /// <summary>Saves the context's tracked changes, <paramref name="form"/>'s among them, writing only what changed.</summary>
    /// <returns>As <see cref="TryUpdateAsync"/>.</returns>
    public static Task<Result> TrySaveChangesAsync(this IRepository<Form> forms, Form form, CancellationToken cancellationToken) =>
        SaveAsync(forms, form, () => forms.SaveChangesAsync(cancellationToken), cancellationToken);

    /// <summary>Runs <paramref name="save"/>. A refused one only says that the row moved, so the form is looked up again
    /// to tell a deleted form from a changed one.</summary>
    private static async Task<Result> SaveAsync(IRepository<Form> forms, Form form, Func<Task> save, CancellationToken cancellationToken)
    {
        try
        {
            await save();
            return Result.Success();
        }
        catch (FormChangedException)
        {
            return await forms.AnyAsync(new FormSpecifications.ByIdReadOnly(form.Id), cancellationToken)
                ? Result.Conflict(CHANGED_MEANWHILE_MESSAGE)
                : Result.NotFound(DELETED_MEANWHILE_MESSAGE);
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
