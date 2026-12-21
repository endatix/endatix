using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>
/// Saves of a form that report, rather than throw, a save that lost to a concurrent write of the same form. A form save
/// writes the row as it was read, its live definition included, so a stale one must not land.
/// </summary>
public static class FormRepositoryExtensions
{
    internal const string CHANGED_MEANWHILE_MESSAGE = "The form changed while it was being saved. Read it again and retry.";

    /// <summary>Saves <paramref name="form"/> as read and changed.</summary>
    /// <returns>Success, or <see cref="ResultStatus.Conflict"/> when another writer saved the form since it was read.</returns>
    public static async Task<Result> TryUpdateAsync(this IRepository<Form> forms, Form form, CancellationToken cancellationToken)
    {
        try
        {
            await forms.UpdateAsync(form, cancellationToken);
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
