using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Forms.PartialUpdate;
using Endatix.Core.UseCases.Forms.Update;
using MediatR;

namespace Endatix.Core.Tests.UseCases.Forms;

/// <summary>Who may close or open a form, through both handlers that can.</summary>
public sealed class OpenStatePermissionTests
{
    private const string REFUSAL = "No.";

    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();
    private readonly ICurrentUserAuthorizationService _authorizationService = Substitute.For<ICurrentUserAuthorizationService>();

    public OpenStatePermissionTests() =>
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Forbidden(REFUSAL));

    [Theory]
    [InlineData(true, true, false, ResultStatus.Forbidden)]
    [InlineData(true, false, true, ResultStatus.Forbidden)]
    [InlineData(true, true, true, ResultStatus.Ok)]
    [InlineData(false, true, false, ResultStatus.Ok)]
    [InlineData(false, false, true, ResultStatus.Ok)]
    public async Task Handle_WithoutPublishPermission_RefusesOnlyToCloseOrOpenAPublishedForm(
        bool isPublished, bool isEnabled, bool requested, ResultStatus expected)
    {
        foreach (var handle in Handlers())
        {
            // Arrange
            var form = StoredForm(isPublished, isEnabled);

            // Act
            var result = await handle(requested);

            // Assert
            result.Status.Should().Be(expected);
            form.IsEnabled.Should().Be(expected == ResultStatus.Ok ? requested : isEnabled);
        }
    }

    [Fact]
    public async Task Handle_WithPublishPermission_ClosesAPublishedForm()
    {
        _authorizationService.ValidateAccessAsync(Actions.Forms.Publish, Arg.Any<CancellationToken>()).Returns(Result.Success());
        foreach (var handle in Handlers())
        {
            // Arrange
            var form = StoredForm(isPublished: true, isEnabled: true);

            // Act
            var result = await handle(false);

            // Assert
            result.Status.Should().Be(ResultStatus.Ok);
            form.IsEnabled.Should().BeFalse();
        }
    }

    private Form StoredForm(bool isPublished, bool isEnabled)
    {
        var form = Form.Create(new FormCreateArgs(SampleData.TENANT_ID, SampleData.FORM_NAME_1, IsEnabled: isEnabled));
        _forms.GetByIdAsync(1L, Arg.Any<CancellationToken>()).Returns(form);
        _forms.AnyAsync(Arg.Any<PublishedFormSpec>(), Arg.Any<CancellationToken>()).Returns(isPublished);
        return form;
    }

    private IEnumerable<Func<bool, Task<Result<Form>>>> Handlers()
    {
        var submissions = Substitute.For<IRepository<Submission>>();
        var mediator = Substitute.For<IMediator>();
        var folders = FolderAssignmentPolicyStub.Relaxed(SampleData.TENANT_ID);
        var patch = new PartialUpdateFormHandler(_forms, Substitute.For<IRepository<Theme>>(), submissions, mediator, folders, _authorizationService);
        var put = new UpdateFormHandler(_forms, submissions, mediator, folders, _authorizationService);
        yield return isEnabled => patch.Handle(new PartialUpdateFormCommand(1) { IsEnabled = isEnabled }, CancellationToken.None);
        yield return isEnabled => put.Handle(new UpdateFormCommand(1, SampleData.FORM_NAME_1, null, isEnabled), CancellationToken.None);
    }
}
