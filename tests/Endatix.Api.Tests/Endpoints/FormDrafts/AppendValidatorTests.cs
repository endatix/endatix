using System.Text.Json;
using Endatix.Api.Endpoints.FormDrafts;
using FluentValidation.TestHelper;

namespace Endatix.Api.Tests.Endpoints.FormDrafts;

#pragma warning disable ENDATIX0010 // Subject under test: experimental draft endpoint types
public class AppendValidatorTests
{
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
        var result = _validator.TestValidate(Batch(AppendValidator.MAX_RECORDS));

        result.ShouldNotHaveValidationErrorFor(x => x.Records);
    }

    [Fact]
    public void Validate_BatchOverTheRecordLimit_RefusesTheRecords()
    {
        var result = _validator.TestValidate(Batch(AppendValidator.MAX_RECORDS + 1));

        result.ShouldHaveValidationErrorFor(x => x.Records);
    }
}
#pragma warning restore ENDATIX0010
