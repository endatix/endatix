using Endatix.Api.Endpoints.Admin.Tenants;
using Endatix.Api.Endpoints.TenantSettings;
using FluentValidation.TestHelper;

namespace Endatix.Api.Tests.Endpoints.Admin.Tenants;

public sealed class TenantValidatorTests
{
    private const long TENANT_ID = 4242;

    private readonly CreateTenantValidator _createValidator = new();
    private readonly UpdateTenantValidator _updateValidator = new();

    [Theory]
    [InlineData("  x  ")]
    [InlineData("     ")]
    public void Create_NameShorterThanMinimumOnceTrimmed_IsRejected(string name)
    {
        var result = _createValidator.TestValidate(new CreateTenantRequest { Name = name });

        result.ShouldHaveValidationErrorFor(request => request.Name);
    }

    [Fact]
    public void Create_PaddedNameLongEnoughOnceTrimmed_IsAccepted()
    {
        var result = _createValidator.TestValidate(new CreateTenantRequest { Name = "  Acme  " });

        result.ShouldNotHaveValidationErrorFor(request => request.Name);
    }

    [Theory]
    [InlineData("  x  ")]
    [InlineData("     ")]
    public void Update_NameShorterThanMinimumOnceTrimmed_IsRejected(string name)
    {
        var result = _updateValidator.TestValidate(
            new UpdateTenantRequest { TenantId = TENANT_ID, Name = name });

        result.ShouldHaveValidationErrorFor(request => request.Name);
    }

    [Fact]
    public void Update_OmittedName_IsNotValidated()
    {
        var result = _updateValidator.TestValidate(
            new UpdateTenantRequest { TenantId = TENANT_ID, AllowSelfRegistration = true });

        result.ShouldNotHaveValidationErrorFor(request => request.Name);
    }

    [Fact]
    public void Update_NoFieldsProvided_IsRejected()
    {
        var result = _updateValidator.TestValidate(new UpdateTenantRequest { TenantId = TENANT_ID });

        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("Acme\u202Emoc", "a direction override")]
    [InlineData("Ac\u200Bme", "a zero-width space")]
    [InlineData("Acme\nGlobal", "a line break")]
    [InlineData("Acme\U000E0001", "a format character outside the basic plane")]
    public void A_name_with_a_control_or_invisible_character_is_rejected(string name, string because)
    {
        Assert.All(NameErrors(name), errors =>
            errors.Should().Equal(["Name must not contain control or invisible characters."], because));
    }

    [Theory]
    [InlineData("\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645", "Persian uses the zero-width non-joiner")]
    [InlineData("Family \U0001F468\u200D\U0001F469\u200D\U0001F467", "emoji are joined by the zero-width joiner")]
    [InlineData("Société Générale Žižkov", "accents are ordinary letters")]
    public void A_name_people_write_is_accepted(string name, string because)
    {
        Assert.All(NameErrors(name), errors => errors.Should().BeEmpty(because));
    }

    /// <summary>The name's errors on each of the three requests that take one.</summary>
    private string[][] NameErrors(string name)
    {
        FluentValidation.Results.ValidationResult[] results =
        [
            _createValidator.Validate(new CreateTenantRequest { Name = name }),
            _updateValidator.Validate(new UpdateTenantRequest { TenantId = TENANT_ID, Name = name }),
            new PartialUpdateTenantSettingsValidator().Validate(new PartialUpdateTenantSettingsRequest { Name = name }),
        ];
        return [.. results.Select(result => result.Errors.Where(error => error.PropertyName == "Name").Select(error => error.ErrorMessage).ToArray())];
    }
}
