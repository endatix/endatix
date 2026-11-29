using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Forms;

internal static class FormRevisionWrite
{
    /// <summary>Map only a rejected save. A notification failure after commit cannot undo the write.</summary>
    internal static async Task<Result<T>> SaveAndNotifyAsync<T>(Task save, Func<Task> notify, Result<T> success)
    {
        try
        {
            await save;
        }
        catch (FormRevisionConflictException conflict)
        {
            return conflict.Conflict<T>();
        }
        await notify();
        return success;
    }
}
