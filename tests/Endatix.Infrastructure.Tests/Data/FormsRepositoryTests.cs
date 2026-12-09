using Endatix.Core.Abstractions.Data;
using Endatix.Core.Entities;
using Endatix.Core.Tests;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Data;

public class FormsRepositoryTests
{
    private readonly AppDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly FormsRepository _sut;

    public FormsRepositoryTests()
    {
        _dbContext = Substitute.For<AppDbContext>();
        var database = Substitute.For<DatabaseFacade>(_dbContext);
        database.CurrentTransaction.Returns((IDbContextTransaction?)null);
        _dbContext.Database.Returns(database);
        _unitOfWork = Substitute.For<IUnitOfWork>();
        _sut = new FormsRepository(_dbContext, _unitOfWork, new EndatixSpecificationEvaluator([]));
    }

    [Fact]
    public async Task CreateFormWithDefinitionAsync_ShouldCommitTransaction_WhenSuccessful()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "form", Description: "description", IsEnabled: true));
        var formDefinition = new FormDefinition(SampleData.TENANT_ID);

        // Act
        await _sut.CreateFormWithDefinitionAsync(form, formDefinition, TestContext.Current.CancellationToken);

        // Assert
        await _unitOfWork.Received(1).BeginTransactionAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).CommitTransactionAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().RollbackTransactionAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateFormWithDefinitionAsync_ShouldRollbackTransaction_WhenExceptionThrown()
    {
        // Arrange
        var form = Form.Create(new FormCreateArgs(TenantId: SampleData.TENANT_ID, Name: "form", Description: "description", IsEnabled: true));
        var formDefinition = new FormDefinition(SampleData.TENANT_ID);
        _dbContext.Set<FormDefinition>().When(x => x.Add(formDefinition)).Do(x => { throw new Exception("Test exception"); });

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() => _sut.CreateFormWithDefinitionAsync(form, formDefinition, TestContext.Current.CancellationToken));

        await _unitOfWork.Received(1).BeginTransactionAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).RollbackTransactionAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().CommitTransactionAsync(Arg.Any<CancellationToken>());
    }
}
