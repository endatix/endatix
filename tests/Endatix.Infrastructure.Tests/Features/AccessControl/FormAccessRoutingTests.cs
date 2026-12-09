using Ardalis.Specification;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.AccessControl;

namespace Endatix.Infrastructure.Tests.Features.AccessControl;

/// <summary>
/// A host's own scope reader is not a routing reader: that scope reader decides whether the form exists, is open and
/// is public, and gives its tenant. Only a private form's routing data comes from the shipped specification. The
/// built-in reader's path runs in the form runtime flow tests.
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_HostScopeReader_FormMissingOrDisabledInTheScope_ReturnsNullWithoutReadingRouting(bool disabled)
    {
        // Arrange
        var reader = Substitute.For<IFormRuntimeScopeReader>();
        if (disabled)
        {
            reader.GetAsync(FormId, Arg.Any<CancellationToken>())
                .Returns(new FormRuntimeScope(FormId, FormTenantId, IsPublic: true, IsEnabled: false));
        }

        // Act
        var result = await new FormAccessRouting(reader, _forms).ReadAsync(FormId, TestContext.Current.CancellationToken);

        // Assert
        result.Should().BeNull();
        await _forms.DidNotReceive().FirstOrDefaultAsync(
            Arg.Any<ISpecification<Form, FormProjections.FormAccessRoutingDto>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReadAsync_HostScopeReader_PublicForm_RoutesFromTheScopeWithoutTheTenantFilteredRead()
    {
        // Arrange
        var reader = Substitute.For<IFormRuntimeScopeReader>();
        reader.GetAsync(FormId, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FormId, FormTenantId, IsPublic: true, IsEnabled: true));

        // Act
        var result = await new FormAccessRouting(reader, _forms).ReadAsync(FormId, TestContext.Current.CancellationToken);

        // Assert
        result.Should().Be(new FormProjections.FormAccessRoutingDto(IsPublic: true, LimitOnePerUser: false, FormId) { TenantId = FormTenantId });
        await _forms.DidNotReceive().FirstOrDefaultAsync(
            Arg.Any<ISpecification<Form, FormProjections.FormAccessRoutingDto>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A private form another tenant cannot read in its own tenant reads as missing.</summary>
    [Fact]
    public async Task ReadAsync_HostScopeReader_PrivateFormHiddenByTheTenantFilter_ReturnsNull()
    {
        // Arrange
        var reader = Substitute.For<IFormRuntimeScopeReader>();
        reader.GetAsync(FormId, Arg.Any<CancellationToken>())
            .Returns(new FormRuntimeScope(FormId, FormTenantId, IsPublic: false, IsEnabled: true));

        // Act
        var result = await new FormAccessRouting(reader, _forms).ReadAsync(FormId, TestContext.Current.CancellationToken);

        // Assert
        result.Should().BeNull();
    }
}
