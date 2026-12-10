using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.SearchCopy;
using Endatix.Modules.Reporting.Persistence;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema;

/// <summary>
/// Early-exit processor cases. Replace vs merge gate + persist behavior are covered by
/// FormSchemaCompilerTests and FormSchemaProcessorReplaceMergeIntegrationTests (real AppDbContext).
/// </summary>
public class FormSchemaProcessorTests
{
    private const long TenantId = 1;
    private const long FormId = 100;
    private const long FormDefinitionId = 200;

    [Fact]
    public async Task FormSchemaProcessor_ProcessAsync_WithMissingDefinition_DoesNotPersistSchema()
    {
        var formsRepository = Substitute.For<IFormsRepository>();
        var schemaRepository = Substitute.For<IFormSchemaRepository>();
        var flattenedRepository = Substitute.For<IFlattenedSubmissionRepository>();
        formsRepository.SingleOrDefaultAsync(Arg.Any<DefinitionByFormAndDefinitionIdSpec>(), Arg.Any<CancellationToken>())
            .Returns((FormDefinition?)null);

        var processor = CreateProcessor(
            formsRepository,
            schemaRepository,
            flattenedRepository);

        await processor.ProcessAsync(TenantId, FormId, formDefinitionId: 999, cancellationToken: TestContext.Current.CancellationToken);

        await schemaRepository.DidNotReceive().LockAndGetByFormIdAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await schemaRepository.DidNotReceive().SaveAsync(Arg.Any<FormSchemaEntity>(), Arg.Any<CancellationToken>());
        await flattenedRepository.DidNotReceive()
            .DeleteByFormIdAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FormSchemaProcessor_CompileForRebuildAsync_WithMissingDefinition_ReportsItAndRunsNoWork()
    {
        var formsRepository = Substitute.For<IFormsRepository>();
        var schemaRepository = Substitute.For<IFormSchemaRepository>();
        formsRepository.SingleOrDefaultAsync(Arg.Any<DefinitionByFormAndDefinitionIdSpec>(), Arg.Any<CancellationToken>())
            .Returns((FormDefinition?)null);
        var processor = CreateProcessor(formsRepository, schemaRepository, Substitute.For<IFlattenedSubmissionRepository>());
        var workRan = false;

        var outcome = await processor.CompileForRebuildAsync(
            new SchemaCompileWork(TenantId, FormId, 999, Replace: true, (_, _) =>
            {
                workRan = true;
                return Task.CompletedTask;
            }),
            TestContext.Current.CancellationToken);

        outcome.Should().Be(SchemaCompileOutcome.DefinitionNotFound);
        workRan.Should().BeFalse();
        await schemaRepository.DidNotReceive().SaveAsync(Arg.Any<FormSchemaEntity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FormSchemaProcessor_ProcessAsync_WithTenantMismatch_ThrowsInvalidOperationException()
    {
        var formsRepository = Substitute.For<IFormsRepository>();
        var schemaRepository = Substitute.For<IFormSchemaRepository>();
        var flattenedRepository = Substitute.For<IFlattenedSubmissionRepository>();
        FormDefinition definition = new(tenantId: 2, jsonData: """{"pages":[]}""") { Id = FormDefinitionId };
        formsRepository.SingleOrDefaultAsync(Arg.Any<DefinitionByFormAndDefinitionIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(definition);

        var processor = CreateProcessor(
            formsRepository,
            schemaRepository,
            flattenedRepository);

        Func<Task> act = () => processor.ProcessAsync(TenantId, FormId, FormDefinitionId, cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Tenant mismatch*");
        await schemaRepository.DidNotReceive().SaveAsync(Arg.Any<FormSchemaEntity>(), Arg.Any<CancellationToken>());
    }

    private static FormSchemaProcessor CreateProcessor(
        IFormsRepository formsRepository,
        IFormSchemaRepository schemaRepository,
        IFlattenedSubmissionRepository flattenedRepository) =>
        new(
            formsRepository,
            schemaRepository,
            flattenedRepository,
            Substitute.For<IReportingUnitOfWork>(),
            // Early-exit tests never query submissions.
            Substitute.For<AppDbContext>(),
            new FormSchemaCompiler(),
            new FormSearchCopy(
                new DateTimeProvider(),
                new SearchCopyRebuilder(
                    Substitute.For<IReportingDbContext>(),
                    schemaRepository,
                    NullLogger<SearchCopyRebuilder>.Instance),
                new SearchCopyRebuildRequests(
                    Substitute.For<Endatix.Core.Infrastructure.Domain.IRepository<Endatix.Core.Entities.OutboxMessage>>(),
                    new DateTimeProvider(),
                    NullLogger<SearchCopyRebuildRequests>.Instance)),
            NullLogger<FormSchemaProcessor>.Instance);
}
