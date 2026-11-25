using Ardalis.Specification;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.AccessControl;

namespace Endatix.Infrastructure.Tests.Features.AccessControl;

/// <summary>
/// A host's own scope reader is not a routing reader: the routing data comes from the shipped specification and the
/// form's tenant from that scope reader. The built-in reader's path runs in the form runtime flow tests.
/// </summary>
public sealed class FormAccessRoutingTests
{
    private const long FormId = 7L;
    private const long FormTenantId = 3L;

    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();

    [Fact]
    public async Task ReadAsync_HostScopeReader_TakesTheTenantFromTheScope()
    {
        // Arrange
        var reader = Substitute.For<IFormRuntimeScopeReader>();
        reader.GetAsync(FormId, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FormId, FormTenantId, IsPublic: false, IsEnabled: true));
        _forms.FirstOrDefaultAsync(Arg.Any<ISpecification<Form, FormProjections.FormAccessRoutingDto>>(), Arg.Any<CancellationToken>())
            .Returns(new FormProjections.FormAccessRoutingDto(IsPublic: false, LimitOnePerUser: true, FormId));

        // Act
        var result = await new FormAccessRouting(reader, _forms).ReadAsync(FormId, TestContext.Current.CancellationToken);

        // Assert
        result.Should().Be(new FormProjections.FormAccessRoutingDto(IsPublic: false, LimitOnePerUser: true, FormId) { TenantId = FormTenantId });
    }

    [Fact]
    public async Task ReadAsync_HostScopeReader_FormMissingFromTheScope_ReturnsNull()
    {
        // Arrange
        var reader = Substitute.For<IFormRuntimeScopeReader>();
        _forms.FirstOrDefaultAsync(Arg.Any<ISpecification<Form, FormProjections.FormAccessRoutingDto>>(), Arg.Any<CancellationToken>())
            .Returns(new FormProjections.FormAccessRoutingDto(IsPublic: false, LimitOnePerUser: false, FormId));

        // Act
        var result = await new FormAccessRouting(reader, _forms).ReadAsync(FormId, TestContext.Current.CancellationToken);

        // Assert
        result.Should().BeNull();
    }
}
