using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.Rebuilds;
using MediatR;
using NSubstitute;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema;

public sealed class CompileFormSchemaHandlerTests
{
    private const long TenantId = 1;
    private const long FormId = 100;
    private const long FormDefinitionId = 200;

    [Fact]
    public async Task Handle_WhenFormMissing_ReturnsNotFound()
    {
        IRepository<Form> formsRepository = Substitute.For<IRepository<Form>>();
        formsRepository
            .SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>())
            .Returns((Form?)null);

        IFormSchemaProcessor schemaProcessor = Substitute.For<IFormSchemaProcessor>();
        CompileFormSchemaHandler handler = new(formsRepository, schemaProcessor, Substitute.For<ISender>());

        Result<CompileFormSchemaResult> result = await handler.Handle(
            new CompileFormSchemaCommand(FormId, TenantId),
            TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.NotFound);
        await schemaProcessor.DidNotReceive()
            .ProcessAsync(
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<long>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenActiveDefinitionExists_CompilesSchema()
    {
        Form form = Form.Create(new FormCreateArgs(TenantId: TenantId, Name: "Test form"));
        form.Id = FormId;
        FormDefinition definition = new(TenantId, isDraft: false, """{"pages":[]}""")
        {
            Id = FormDefinitionId,
        };
        form.AddFormDefinition(definition);
        form.SetActiveFormDefinition(definition);

        IRepository<Form> formsRepository = Substitute.For<IRepository<Form>>();
        formsRepository
            .SingleOrDefaultAsync(Arg.Any<ActiveFormDefinitionByFormIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(form);

        IFormSchemaProcessor schemaProcessor = Substitute.For<IFormSchemaProcessor>();
        CompileFormSchemaHandler handler = new(formsRepository, schemaProcessor, Substitute.For<ISender>());

        Result<CompileFormSchemaResult> result = await handler.Handle(
            new CompileFormSchemaCommand(FormId, TenantId),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FormDefinitionId.Should().Be(FormDefinitionId);
        await schemaProcessor.Received(1)
            .ProcessAsync(TenantId, FormId, FormDefinitionId, replace: false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenReplaceTrue_StartsAReplacingRebuildInsteadOfCompiling()
    {
        IRepository<Form> formsRepository = Substitute.For<IRepository<Form>>();
        IFormSchemaProcessor schemaProcessor = Substitute.For<IFormSchemaProcessor>();
        ISender sender = Substitute.For<ISender>();
        sender.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new RebuildStarted(View(), FormDefinitionId)));
        CompileFormSchemaHandler handler = new(formsRepository, schemaProcessor, sender);

        Result<CompileFormSchemaResult> result = await handler.Handle(
            new CompileFormSchemaCommand(FormId, TenantId, Replace: true, UserId: 7),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.FormDefinitionId.Should().Be(FormDefinitionId);
        await sender.Received(1).Send(
            Arg.Is<StartRebuildCommand>(start => start.TenantId == TenantId && start.FormId == FormId
                && start.Replace && start.Force && start.UserId == 7
                && start.Scopes.SequenceEqual(ReportingRebuildScopes.All)),
            Arg.Any<CancellationToken>());
        await schemaProcessor.DidNotReceiveWithAnyArgs()
            .ProcessAsync(default, default, default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_WhenReplaceTrue_AndARebuildRuns_ReturnsItsConflict()
    {
        ISender sender = Substitute.For<ISender>();
        sender.Send(Arg.Any<StartRebuildCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<RebuildStarted>.Conflict(new ExistingResource("rebuild_in_progress", "rebuildId", "9"), "busy"));
        CompileFormSchemaHandler handler = new(
            Substitute.For<IRepository<Form>>(), Substitute.For<IFormSchemaProcessor>(), sender);

        Result<CompileFormSchemaResult> result = await handler.Handle(
            new CompileFormSchemaCommand(FormId, TenantId, Replace: true),
            TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().Be(new ExistingResource("rebuild_in_progress", "rebuildId", "9"));
    }

    private static RebuildView View() => new(
        1, FormId, new RebuildModeView(true, true, ReportingRebuildScopes.All), ReportingRebuildStatus.Queued, null,
        new RebuildProgressView(ReportingRebuildScopes.Completed, 0, 0, 0), [], null, false, DateTime.UtcNow, null, null);
}
