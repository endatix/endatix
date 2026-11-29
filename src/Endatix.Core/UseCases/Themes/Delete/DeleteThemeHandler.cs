using Ardalis.GuardClauses;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.UseCases.Themes.Delete;

/// <summary>
/// Handler for deleting a theme.
/// </summary>
public class DeleteThemeHandler(
    IRepository<Theme> themeRepository,
    IRepository<Form> formRepository,
    IUnitOfWork unitOfWork,
    ILogger<DeleteThemeHandler> logger
) : ICommandHandler<DeleteThemeCommand, Result<string>>
{
    /// <summary>
    /// Handles the deletion of a theme with transaction support.
    /// </summary>
    /// <param name="request">The command containing the theme ID to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success result if deleted, NotFound if theme doesn't exist.</returns>
    public async Task<Result<string>> Handle(DeleteThemeCommand request, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(request.ThemeId);

        try
        {
            await unitOfWork.BeginTransactionAsync(cancellationToken);

            var theme = await themeRepository.GetByIdAsync(request.ThemeId, cancellationToken);
            if (theme == null)
            {
                await unitOfWork.RollbackTransactionAsync(cancellationToken);
                return Result.NotFound($"Theme with ID {request.ThemeId} not found");
            }

            await ClearFormThemesAsync(request.ThemeId, cancellationToken);

            await themeRepository.DeleteAsync(theme, cancellationToken);

            // Single SaveChanges for all modifications
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await unitOfWork.CommitTransactionAsync(cancellationToken);

            return Result.Success(theme.Id.ToString());
        }
        catch (Endatix.Core.Exceptions.FormRevisionConflictException conflict)
        {
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            return conflict.Conflict<string>();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete theme {ThemeId}", request.ThemeId);
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            return Result.Error("Failed to delete theme.");
        }
    }

    private async Task ClearFormThemesAsync(long themeId, CancellationToken ct)
    {
        var forms = await formRepository.ListAsync(new FormSpecifications.ByThemeId(themeId), ct);
        foreach (var form in forms)
        {
            form.SetTheme(null);
        }
    }
}
