using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Core.Tests.Abstractions.Repositories;

public sealed class FormRepositoryExtensionsTests
{
    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();
    private readonly Form _form = Form.Create(new FormCreateArgs(TenantId: 1, Name: "Form"));

    [Fact]
    public async Task TryUpdateAsync_FormSavedMeanwhile_ConflictsWithoutRunningTheFollowUp()
    {
        // Arrange
        _forms.UpdateAsync(_form, Arg.Any<CancellationToken>()).ThrowsAsync(new FormChangedException("changed"));
        _forms.AnyAsync(Arg.Any<FormSpecifications.ByIdReadOnly>(), Arg.Any<CancellationToken>()).Returns(true);
        var followUps = 0;

        // Act
        var result = await _forms.TryUpdateAsync(_form, TestContext.Current.CancellationToken)
            .ThenAsync(() => Task.FromResult(++followUps), Result.Success(_form));

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Errors.Should().ContainSingle().Which.Should().Be(FormRepositoryExtensions.CHANGED_MEANWHILE_MESSAGE);
        followUps.Should().Be(0);
    }

    [Fact]
    public async Task TryUpdateAsync_FormDeletedMeanwhile_IsNotFound()
    {
        // Arrange
        _forms.UpdateAsync(_form, Arg.Any<CancellationToken>()).ThrowsAsync(new FormChangedException("changed"));
        _forms.AnyAsync(Arg.Any<FormSpecifications.ByIdReadOnly>(), Arg.Any<CancellationToken>()).Returns(false);

        // Act
        var result = await _forms.TryUpdateAsync(_form, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public async Task TryUpdateAsync_Saved_RunsTheFollowUpAndAnswersTheGivenResult()
    {
        // Arrange
        var followUps = 0;

        // Act
        var result = await _forms.TryUpdateAsync(_form, TestContext.Current.CancellationToken)
            .ThenAsync(() => Task.FromResult(++followUps), Result.Success(_form));

        // Assert
        result.Status.Should().Be(ResultStatus.Ok);
        result.Value.Should().BeSameAs(_form);
        followUps.Should().Be(1);
        await _forms.Received(1).UpdateAsync(_form, Arg.Any<CancellationToken>());
    }
}
