using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.UseCases.Folders.Delete;

/// <summary>
/// Deletes a folder: clears <see cref="Form"/> / <see cref="FormTemplate"/> folder assignments,
/// reparents child folders to root, then removes the folder row.
/// </summary>
public sealed class DeleteFolderHandler(
    IRepository<Folder> folderRepository,
    IRepository<Form> formRepository,
    IRepository<FormTemplate> formTemplateRepository,
    ITenantContext tenantContext,
    IUnitOfWork unitOfWork,
    IMediator mediator,
    ILogger<DeleteFolderHandler> logger) : ICommandHandler<DeleteFolderCommand, Result<string>>
{
    /// <inheritdoc/>
    public async Task<Result<string>> Handle(DeleteFolderCommand request, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(tenantContext.TenantId);

        await unitOfWork.BeginTransactionAsync(cancellationToken);

        Folder? folder;
        try
        {
            folder = await folderRepository.FirstOrDefaultAsync(
                new FolderSpecifications.FolderByIdSpec(request.FolderId),
                cancellationToken);

            if (folder is null)
            {
                await unitOfWork.RollbackTransactionAsync(cancellationToken);
                return Result.NotFound("Folder not found.");
            }

            if (folder.Immutable)
            {
                await unitOfWork.RollbackTransactionAsync(cancellationToken);
                return Result<string>.Conflict("Locked folders cannot be deleted.");
            }

            await ClearAssignmentsAsync(request.FolderId, cancellationToken);
            await folderRepository.DeleteAsync(folder, cancellationToken);

            await unitOfWork.SaveChangesAsync(cancellationToken);
            await unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch (FormRevisionConflictException conflict)
        {
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            return conflict.Conflict<string>();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to delete folder {FolderId}", request.FolderId);
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            return Result.Error("Failed to delete folder.");
        }
        await NotifyDeletedAsync(folder, cancellationToken);
        return Result.Success(folder.Id.ToString());
    }

    private async Task NotifyDeletedAsync(Folder folder, CancellationToken ct)
    {
        try
        {
            await mediator.Publish(new FolderDeletedEvent(folder), ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Folder {FolderId} was deleted, but its notification failed", folder.Id);
        }
    }

    private async Task ClearAssignmentsAsync(long folderId, CancellationToken ct)
    {
        var forms = await formRepository.ListAsync(new FormSpecifications.ByFolderId(folderId), ct);
        var templates = await formTemplateRepository.ListAsync(new FormTemplateSpecifications.ByFolderId(folderId), ct);
        foreach (var item in forms.Cast<IHasFolder>().Concat(templates))
        {
            item.ClearFolder();
        }
        var children = await folderRepository.ListAsync(new FolderSpecifications.ByParentFolderIdSpec(folderId), ct);
        foreach (var child in children)
        {
            child.ParentFolderId = null;
        }
    }
}
