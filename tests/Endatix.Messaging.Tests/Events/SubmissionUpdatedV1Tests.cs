using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Events;
using Endatix.Messaging.Events;

namespace Endatix.Messaging.Tests.Events;

public sealed class SubmissionUpdatedV1Tests
{
    private const string FILE_NAME = "submission.updated.v1.json";

    private static readonly CloudEvent _example = EventContractFiles.Example(FILE_NAME);

    [Fact]
    public void ReadData_Example_ReadsTheRecord()
    {
        // Act
        var data = _example.ReadData<SubmissionUpdatedV1>();

        // Assert
        data.Should().BeEquivalentTo(new SubmissionUpdatedV1
        {
            FormId = "1462938475610112345",
            SubmissionId = "1462938475610112678",
            Changes = [SubmissionUpdatedV1Changes.Answers, SubmissionUpdatedV1Changes.Metadata]
        });
        _example.Type.Should().Be(SubmissionUpdatedEvent.EventTypeName);
    }

    [Theory]
    [InlineData("formId")]
    [InlineData("submissionId")]
    [InlineData("changes")]
    public async Task RequiredField_MissingOrNull_IsRejectedByRecordAndSchema(string field)
    {
        // Arrange
        var schema = await EventContractFiles.SchemaAsync(FILE_NAME);
        var missing = ExampleData();
        missing.Remove(field);
        var isNull = ExampleData();
        isNull[field] = null;

        foreach (var data in new[] { missing, isNull })
        {
            // Act
            var read = () => Reading(data);
            var errors = schema.Validate(data.ToJsonString());

            // Assert
            read.Should().Throw<InvalidMessageException>().WithMessage($"*{field}*");
            errors.Should().ContainSingle().Which.Property.Should().Be(field);
        }
    }

    [Fact]
    public async Task UnknownField_IsAcceptedByRecordAndSchema()
    {
        // Arrange
        var schema = await EventContractFiles.SchemaAsync(FILE_NAME);
        var data = ExampleData();
        data["addedLater"] = 1;

        // Act
        var record = Reading(data);
        var errors = schema.Validate(data.ToJsonString());

        // Assert
        record.Should().BeEquivalentTo(_example.ReadData<SubmissionUpdatedV1>());
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Changes_EveryKindInCore_HasOneValueInTheSchema()
    {
        // Arrange
        var kinds = Enum.GetValues<SubmissionChangeKinds>().Where(kind => kind != SubmissionChangeKinds.None);

        // Act
        var values = EventContractFiles.AllowedItems(FILE_NAME, "changes");

        // Assert
        values.Should().BeEquivalentTo(kinds.Select(kind => kind.ToWireValue()));
    }

    [Fact]
    public void Serialize_EveryChange_WritesTheSchemaValuesAndReadsThemBack()
    {
        // Arrange
        var every = _example.ReadData<SubmissionUpdatedV1>() with { Changes = Enum.GetValues<SubmissionUpdatedV1Changes>() };

        // Act
        var data = JsonSerializer.SerializeToNode(every)!.AsObject();

        // Assert
        data["changes"]!.AsArray().Select(value => value!.GetValue<string>())
            .Should().Equal(EventContractFiles.AllowedItems(FILE_NAME, "changes"));
        Reading(data).Should().BeEquivalentTo(every);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""["answers","answers"]""", SubmissionUpdatedV1Changes.Answers, SubmissionUpdatedV1Changes.Answers)]
    public void Serialize_ListTheSchemaRefuses_WritesItUnchecked(string expected, params SubmissionUpdatedV1Changes[] changes)
    {
        // Arrange
        var record = _example.ReadData<SubmissionUpdatedV1>() with { Changes = changes };

        // Act
        var data = JsonSerializer.SerializeToNode(record)!;

        // Assert
        data["changes"]!.ToJsonString().Should().Be(expected);
    }

    [Fact]
    public void Serialize_UndefinedValue_ThrowsJsonExceptionNamingIt()
    {
        // Arrange
        var record = _example.ReadData<SubmissionUpdatedV1>() with { Changes = [(SubmissionUpdatedV1Changes)42] };

        // Act
        var write = () => JsonSerializer.Serialize(record);

        // Assert
        write.Should().Throw<JsonException>().WithMessage("*'42'*SubmissionUpdatedV1Changes*");
    }

    [Theory]
    [InlineData("""[]""", "is empty")]
    [InlineData("""["answers","answers"]""", "'answers' twice")]
    [InlineData("""["status"]""", "'status'")]
    [InlineData("""["Answers"]""", "'Answers'")]
    [InlineData("""["answers,metadata"]""", "'answers,metadata'")]
    [InlineData("""[0]""", "not a string")]
    [InlineData("""[null]""", "not a string")]
    [InlineData("\"answers\"", "not a list")]
    public async Task Changes_NotAllowed_IsRefusedByRecordWithAReasonAndBySchema(string changes, string reason)
    {
        // Arrange
        var schema = await EventContractFiles.SchemaAsync(FILE_NAME);
        var data = ExampleData();
        data["changes"] = JsonNode.Parse(changes);

        // Act
        var read = () => Reading(data);
        var errors = schema.Validate(data.ToJsonString());

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage($"*$.changes*{reason}*");
        errors.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("formId", "0")]
    [InlineData("submissionId", "12a")]
    public async Task Id_NotAPositiveNumber_IsRefusedBySchema(string field, string value)
    {
        // Arrange
        var schema = await EventContractFiles.SchemaAsync(FILE_NAME);
        var data = ExampleData();
        data[field] = value;

        // Act
        var errors = schema.Validate(data.ToJsonString());

        // Assert
        errors.Should().ContainSingle().Which.Property.Should().Be(field);
    }

    private static JsonObject ExampleData() => JsonNode.Parse(_example.Data!.Value.GetRawText())!.AsObject();

    private static SubmissionUpdatedV1 Reading(JsonObject data) =>
        (_example with { Data = JsonSerializer.SerializeToElement(data) }).ReadData<SubmissionUpdatedV1>();
}
