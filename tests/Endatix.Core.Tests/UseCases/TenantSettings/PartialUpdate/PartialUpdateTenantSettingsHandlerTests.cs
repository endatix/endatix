using Endatix.Core.Abstractions;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.TenantSettings;
using Endatix.Core.UseCases.TenantSettings.Get;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using MediatR;
using Tenant = Endatix.Core.Entities.Tenant;
using TenantSettingsEntity = Endatix.Core.Entities.TenantSettings;

namespace Endatix.Core.Tests.UseCases.TenantSettings.PartialUpdate;

public class PartialUpdateTenantSettingsHandlerTests
{
    private readonly IRepository<TenantSettingsEntity> _repository;
    private readonly IRepository<Tenant> _tenantRepository;
    private readonly ITenantContext _tenantContext;
    private readonly IMediator _mediator;
    private readonly PartialUpdateTenantSettingsHandler _handler;

    public PartialUpdateTenantSettingsHandlerTests()
    {
        _repository = Substitute.For<IRepository<TenantSettingsEntity>>();
        _tenantRepository = Substitute.For<IRepository<Tenant>>();
        _tenantContext = Substitute.For<ITenantContext>();
        _mediator = Substitute.For<IMediator>();
        _handler = new PartialUpdateTenantSettingsHandler(_repository, _tenantRepository, _tenantContext, _mediator);
    }

    [Fact]
    public async Task Handle_TenantSettingsNotFound_ReturnsNotFoundResult()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns((TenantSettingsEntity?)null);

        var command = new PartialUpdateTenantSettingsCommand();
        var result = await _handler.Handle(command, CancellationToken.None);

        result.Status.Should().Be(ResultStatus.NotFound);
        result.Errors.Should().Contain("Tenant settings not found.");
    }

    [Fact]
    public async Task Handle_NoPropertiesSet_ReturnsCurrentSettings()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var settings = new TenantSettingsEntity(SampleData.TENANT_ID);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(settings);

        var getResult = Result.Success(new TenantSettingsDto
        {
            TenantId = SampleData.TENANT_ID,
            RequireFolderAssignment = false
        });
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(getResult);

        var command = new PartialUpdateTenantSettingsCommand();
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _repository.DidNotReceive().UpdateAsync(Arg.Any<TenantSettingsEntity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_RequireFolderAssignmentTrue_UpdatesAndReturnsSettings()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var settings = new TenantSettingsEntity(SampleData.TENANT_ID);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(settings);

        var getResult = Result.Success(new TenantSettingsDto
        {
            TenantId = SampleData.TENANT_ID,
            RequireFolderAssignment = true
        });
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(getResult);

        var command = new PartialUpdateTenantSettingsCommand { RequireFolderAssignment = true };
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.RequireFolderAssignment.Should().BeTrue();
        await _repository.Received(1).UpdateAsync(settings, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_RequireFolderAssignmentFalse_UpdatesAndReturnsSettings()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var settings = new TenantSettingsEntity(SampleData.TENANT_ID);
        settings.UpdateRequireFolderAssignment(true);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(settings);

        var getResult = Result.Success(new TenantSettingsDto
        {
            TenantId = SampleData.TENANT_ID,
            RequireFolderAssignment = false
        });
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(getResult);

        var command = new PartialUpdateTenantSettingsCommand { RequireFolderAssignment = false };
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.RequireFolderAssignment.Should().BeFalse();
        await _repository.Received(1).UpdateAsync(settings, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidCommand_CallsGetQueryToReturnResult()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var settings = new TenantSettingsEntity(SampleData.TENANT_ID);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(settings);

        var getResult = Result.Success(new TenantSettingsDto
        {
            TenantId = SampleData.TENANT_ID,
            SubmissionTokenExpiryHours = 24,
            RequireFolderAssignment = true
        });
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(getResult);

        var command = new PartialUpdateTenantSettingsCommand { RequireFolderAssignment = true };
        var result = await _handler.Handle(command, CancellationToken.None);

        await _mediator.Received(1).Send(new GetTenantSettingsQuery(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SubmissionTokenExpiryHours_UpdatesAndReturnsSettings()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var settings = new TenantSettingsEntity(SampleData.TENANT_ID, submissionTokenExpiryHours: 24);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(settings);

        var getResult = Result.Success(new TenantSettingsDto
        {
            TenantId = SampleData.TENANT_ID,
            SubmissionTokenExpiryHours = 168,
        });
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(getResult);

        var command = new PartialUpdateTenantSettingsCommand { SubmissionTokenExpiryHours = 168 };
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        settings.SubmissionTokenExpiryHours.Should().Be(168);
        await _repository.Received(1).UpdateAsync(settings, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ClearSubmissionTokenExpiryHours_SetsNull()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        var settings = new TenantSettingsEntity(SampleData.TENANT_ID, submissionTokenExpiryHours: 24);
        _repository.FirstOrDefaultAsync(
                Arg.Any<TenantSettingsByTenantIdSpec>(),
                Arg.Any<CancellationToken>())
            .Returns(settings);

        var getResult = Result.Success(new TenantSettingsDto
        {
            TenantId = SampleData.TENANT_ID,
            SubmissionTokenExpiryHours = null,
        });
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(getResult);

        var command = new PartialUpdateTenantSettingsCommand { ClearSubmissionTokenExpiryHours = true };
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        settings.SubmissionTokenExpiryHours.Should().BeNull();
        await _repository.Received(1).UpdateAsync(settings, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Name_RenamesTheTenantAndRaisesTheSameEventAsThePlatformRename()
    {
        // Arrange
        GivenSettings();
        var tenant = GivenTenant();

        // Act
        var result = await _handler.Handle(
            new PartialUpdateTenantSettingsCommand { Name = "  Acme Global " }, TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeTrue();
        tenant.Name.Should().Be("Acme Global");
        tenant.ShortUrl.Should().Be("xk9mp2qr");
        tenant.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<TenantUpdatedEvent>();
        await _tenantRepository.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _repository.DidNotReceive().UpdateAsync(Arg.Any<TenantSettingsEntity>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Handle_EmptyName_SavesNothingNotEvenTheOtherSettings(string name)
    {
        // Arrange
        GivenSettings();
        var tenant = GivenTenant();

        // Act
        var result = await _handler.Handle(
            new PartialUpdateTenantSettingsCommand { Name = name, RequireFolderAssignment = true }, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should().Be("Tenant name cannot be empty.");
        tenant.Name.Should().Be("Acme");
        await _repository.DidNotReceive().UpdateAsync(Arg.Any<TenantSettingsEntity>(), Arg.Any<CancellationToken>());
        await _tenantRepository.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_NameAndASetting_SavesOnceAndRaisesOneEvent()
    {
        // Arrange
        GivenSettings();
        var tenant = GivenTenant();

        // Act
        await _handler.Handle(
            new PartialUpdateTenantSettingsCommand { Name = "Contoso", RequireFolderAssignment = true }, TestContext.Current.CancellationToken);

        // Assert
        tenant.DomainEvents.Should().ContainSingle();
        await _repository.Received(1).UpdateAsync(Arg.Any<TenantSettingsEntity>(), Arg.Any<CancellationToken>());
        await _tenantRepository.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private void GivenSettings()
    {
        _tenantContext.TenantId.Returns(SampleData.TENANT_ID);
        _repository.FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(new TenantSettingsEntity(SampleData.TENANT_ID));
        _mediator.Send(Arg.Any<GetTenantSettingsQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new TenantSettingsDto { TenantId = SampleData.TENANT_ID }));
    }

    private Tenant GivenTenant()
    {
        Tenant tenant = new("Acme", "xk9mp2qr") { Id = SampleData.TENANT_ID };
        _tenantRepository.SingleOrDefaultAsync(Arg.Any<TenantSpecifications.ByIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(tenant);
        return tenant;
    }
}
