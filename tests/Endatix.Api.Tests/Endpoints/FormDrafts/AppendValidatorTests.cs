using System.Text.Json;
using Endatix.Api.Endpoints.FormDrafts;
using FluentValidation.TestHelper;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

#pragma warning disable ENDATIX0010 // Subject under test: experimental draft endpoint types
public class AppendValidatorTests
{
    // The limit the README publishes, owned here so a change to the validator's constant fails these tests.
    private const int PUBLISHED_RECORD_LIMIT = 1000;

    private readonly AppendValidator _validator = new();

    private static AppendRequest Batch(int records) => new()
    {
        FormId = 1,
        JsonData = "{}",
        ContentHash = new string('a', 64),
        ClientSessionId = Guid.NewGuid().ToString(),
        Records = Enumerable.Range(0, records).Select(_ => JsonSerializer.Deserialize<JsonElement>("{}")).ToArray()
    };

    [Fact]
    public void Validate_BatchAtTheRecordLimit_AcceptsTheRecords()
    {
        // Arrange
        var batch = Batch(PUBLISHED_RECORD_LIMIT);

        // Act
        var result = _validator.TestValidate(batch);

        // Assert
        result.ShouldNotHaveValidationErrorFor(x => x.Records);
    }

    [Fact]
    public void Validate_BatchOverTheRecordLimit_RefusesTheRecords()
    {
        // Arrange
        var batch = Batch(PUBLISHED_RECORD_LIMIT + 1);

        // Act
        var result = _validator.TestValidate(batch);

        // Assert
        result.ShouldHaveValidationErrorFor(x => x.Records);
    }

    [Fact]
    public void Validate_NullRecords_RefusesTheRecordsWithoutThrowing()
    {
        // Arrange
        var batch = Batch(1);
        batch.Records = null!;

        // Act
        var result = _validator.TestValidate(batch);

        // Assert
        result.ShouldHaveValidationErrorFor(x => x.Records);
    }
}
#pragma warning restore ENDATIX0010
