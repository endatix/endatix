using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.Rebuilds;
using MediatR;

namespace Endatix.Modules.Reporting.Features.FormSchema;

/// <summary>
/// Handler for the compile form schema command. A replace is a Full recompile: it starts a reporting rebuild, which
/// replaces the schema and the rows and records its state, so readiness reports it until every submission is flattened.
/// </summary>
public sealed class CompileFormSchemaHandler(
    IRepository<Form> formsRepository,
    IFormSchemaProcessor schemaProcessor,
    ISender sender) : ICommandHandler<CompileFormSchemaCommand, Result<CompileFormSchemaResult>>
{
    /// <inheritdoc/>
    public Task<Result<CompileFormSchemaResult>> Handle(
        CompileFormSchemaCommand request,
        CancellationToken cancellationToken) =>
        request.Replace ? RebuildAsync(request, cancellationToken) : CompileActiveAsync(request, cancellationToken);

    private async Task<Result<CompileFormSchemaResult>> CompileActiveAsync(
        CompileFormSchemaCommand request,
        CancellationToken cancellationToken)
    {
        ActiveFormDefinitionByFormIdSpec spec = new(request.FormId);
        spec.Query.Where(f => request.TenantId > 0 && f.TenantId == request.TenantId);
        var form = await formsRepository.SingleOrDefaultAsync(spec, cancellationToken);
        if (form is null)
        {
            return Result.NotFound("Form not found.");
        }

        if (form.ActiveDefinition is null)
        {
            return Result.NotFound("Active form definition not found.");
        }

        return await CompileAsync(request, form.ActiveDefinition.Id, cancellationToken);
    }

    private async Task<Result<CompileFormSchemaResult>> RebuildAsync(
        CompileFormSchemaCommand request,
        CancellationToken cancellationToken)
    {
        StartRebuildCommand start = new(
            request.TenantId, request.FormId, Replace: true, Force: true, ReportingRebuildScopes.All, request.UserId);
        var started = await sender.Send(start, cancellationToken);
        return started.Map(rebuild => new CompileFormSchemaResult(request.FormId, rebuild.FormDefinitionId));
    }

    private async Task<Result<CompileFormSchemaResult>> CompileAsync(
        CompileFormSchemaCommand request, long formDefinitionId, CancellationToken cancellationToken)
    {
        try
        {
            await schemaProcessor.ProcessAsync(request.TenantId, request.FormId, formDefinitionId, request.Replace, cancellationToken);
        }
        catch (ReportingSchemaAliasConflictException conflict)
        {
            return Result.Conflict(conflict.Detail);
        }

        return Result.Success(
            new CompileFormSchemaResult(request.FormId, formDefinitionId));
    }
}
