using Endatix.Api.Endpoints.FormDrafts;
using FluentValidation.TestHelper;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

public sealed class DraftDiffValidatorTests
{
    private readonly DraftDiffValidator _validator = new();

    [Fact]
    public void Validate_PublishedTarget_Accepts()
    {
        // Act
        var result = _validator.TestValidate(new DraftDiffRequest { FormId = 1, Against = "published" });

        // Assert
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("3")]
    [InlineData("Published")]
    public void Validate_OtherTarget_RejectsAgainst(string? against)
    {
        // Act
        var result = _validator.TestValidate(new DraftDiffRequest { FormId = 1, Against = against });

        // Assert
        result.ShouldHaveValidationErrorFor(x => x.Against);
    }

    [Fact]
    public void Validate_NonPositiveFormId_RejectsFormId()
    {
        // Act
        var result = _validator.TestValidate(new DraftDiffRequest { FormId = 0, Against = "published" });

        // Assert
        result.ShouldHaveValidationErrorFor(x => x.FormId);
    }
}
