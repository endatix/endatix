using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Events;
using Endatix.Messaging.Events;

namespace Endatix.Messaging.Tests.Events;

public sealed class SubmissionUpdatedV1Tests
{
    private const string FILE_NAME = "submission.updated.v1.json";

    private static readonly CloudEvent _example = EventContractFiles.Example(FILE_NAME);

    public static TheoryData<SubmissionChangeKinds> EveryChange =>
        [.. Enumerable.Range(1, AllKinds()).Select(value => (SubmissionChangeKinds)value)];

    [Fact]
    public void ReadData_Example_ReadsTheRecord()
    {
        // Act
        var data = _example.ReadData<SubmissionUpdatedV1>();

        // Assert
        data.Should().Be(new SubmissionUpdatedV1
        {
            FormId = "1462938475610112345",
            SubmissionId = "1462938475610112678",
            ChangeKind = "answers,metadata"
        });
        _example.Type.Should().Be(SubmissionUpdatedEvent.EventTypeName);
    }

    [Theory]
    [InlineData("formId")]
    [InlineData("submissionId")]
    [InlineData("changeKind")]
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
        record.Should().Be(_example.ReadData<SubmissionUpdatedV1>());
        errors.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task ChangeKind_EveryValueTheCodeWrites_IsAllowedBySchema(SubmissionChangeKinds change)
    {
        // Arrange
        var schema = await EventContractFiles.SchemaAsync(FILE_NAME);
        var data = ExampleData();
        data["changeKind"] = change.ToWireValue();

        // Act
        var errors = schema.Validate(data.ToJsonString());

        // Assert
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("changeKind", "")]
    [InlineData("changeKind", "status")]
    [InlineData("changeKind", "answers, metadata")]
    [InlineData("formId", "0")]
    [InlineData("submissionId", "12a")]
    public async Task Field_ValueTheCodeNeverWrites_IsRejectedBySchema(string field, string value)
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

    private static int AllKinds() => Enum.GetValues<SubmissionChangeKinds>().Aggregate(0, (all, kind) => all | (int)kind);

    private static JsonObject ExampleData() => JsonNode.Parse(_example.Data!.Value.GetRawText())!.AsObject();

    private static SubmissionUpdatedV1 Reading(JsonObject data) =>
        (_example with { Data = JsonSerializer.SerializeToElement(data) }).ReadData<SubmissionUpdatedV1>();
}
