using Endatix.Core.Abstractions.Authorization;

namespace Endatix.Core.Tests.Abstractions.Authorization;

public class FormPublicationPermissionTests
{
    [Fact]
    public void Creator_is_granted_both_editing_and_publication()
    {
        Assert.Contains("forms.edit", SystemRole.Creator.Permissions);
        Assert.Contains("forms.publish", SystemRole.Creator.Permissions);
    }
}
