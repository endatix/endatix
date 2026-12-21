using Endatix.Api.Endpoints.FormPublications;
using Endatix.Core.Entities;
using FluentValidation.TestHelper;

namespace Endatix.Api.Tests.Endpoints.FormPublications;

public class StartValidatorTests
{
    private readonly StartValidator _validator = new();

    [Theory]
    [InlineData(FormPublication.MAX_ACKNOWLEDGEMENTS, false)]
    [InlineData(FormPublication.MAX_ACKNOWLEDGEMENTS + 1, true)]
    public void Validate_AcknowledgementsAtTheLimitTheChecksIssue_PassOnlyUpToIt(int count, bool fails)
    {
        // Arrange
        var proofs = Enumerable.Range(0, count).Select(i => new AcknowledgedFindingProof($"key-{i}", "token")).ToArray();

        // Act
        var result = _validator.TestValidate(new StartRequest { FormId = 1, AcknowledgedFindingProofs = proofs });

        // Assert
        Assert.Equal(fails, result.Errors.Any(e => e.PropertyName == nameof(StartRequest.AcknowledgedFindingProofs)));
    }

    [Theory]
    [InlineData(FormPublication.MAX_ACKNOWLEDGED_KEY_LENGTH, false)]
    [InlineData(FormPublication.MAX_ACKNOWLEDGED_KEY_LENGTH + 1, true)]
    public void Validate_AcknowledgedKeyAtTheLimitTheChecksIssue_PassesOnlyUpToIt(int length, bool fails)
    {
        // Arrange
        var proof = new AcknowledgedFindingProof(new string('k', length), "token");

        // Act
        var result = _validator.TestValidate(new StartRequest { FormId = 1, AcknowledgedFindingProofs = [proof] });

        // Assert
        Assert.Equal(fails, !result.IsValid);
    }
}
