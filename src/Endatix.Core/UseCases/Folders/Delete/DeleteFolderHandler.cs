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

        try
        {
            var folder = await folderRepository.FirstOrDefaultAsync(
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

            var folderId = folder.Id;

            await ReleaseContentsAsync(folderId, cancellationToken);

            await mediator.Publish(new FolderDeletedEvent(folder), cancellationToken);

            await folderRepository.DeleteAsync(folder, cancellationToken);

            await unitOfWork.SaveChangesAsync(cancellationToken);
            await unitOfWork.CommitTransactionAsync(cancellationToken);

            return Result.Success(folderId.ToString());
        }
        catch (FormChangedException)
        {
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            return Result.Conflict("A form in the folder changed while the folder was being deleted. Try again.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to delete folder {FolderId}", request.FolderId);
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            return Result.Error("Failed to delete folder.");
        }
    }

    /// <summary>Clears the folder of its forms and templates, and moves its child folders to the root.</summary>
    private async Task ReleaseContentsAsync(long folderId, CancellationToken cancellationToken)
    {
        var forms = await formRepository.ListAsync(new FormSpecifications.ByFolderId(folderId), cancellationToken);
        foreach (var form in forms)
        {
            form.ClearFolder();
        }

        var templates = await formTemplateRepository.ListAsync(new FormTemplateSpecifications.ByFolderId(folderId), cancellationToken);
        foreach (var template in templates)
        {
            template.ClearFolder();
        }

        var childFolders = await folderRepository.ListAsync(new FolderSpecifications.ByParentFolderIdSpec(folderId), cancellationToken);
        foreach (var child in childFolders)
        {
            child.ParentFolderId = null;
        }
    }
}
