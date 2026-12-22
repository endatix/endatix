using Endatix.EventContracts;

namespace Endatix.Messaging.Tests.Events;

public sealed class GeneratedRecordsTests
{
    private const string HowToFix =
        "the records must match contracts/events. Run `dotnet run --project tools/EventContracts` from the repository root and commit the result";

    [Fact]
    public async Task Generate_CommittedSchemas_MatchesTheCommittedRecords()
    {
        // Arrange
        var committed = EventContractFiles.CommittedRecords();

        // Act
        var generated = await EventRecordGenerator.GenerateAsync(EventContractFiles.SchemaFolder, TestContext.Current.CancellationToken);

        // Assert
        committed.Keys.Should().BeEquivalentTo(generated.Keys, HowToFix);
        foreach (var (file, source) in generated)
        {
            committed[file].Should().Be(source, HowToFix);
        }
    }

    [Theory]
    [InlineData("submission.updated.json")]
    [InlineData("submission.updated.v0.json")]
    [InlineData("Submission.Updated.v1.json")]
    public async Task Generate_SchemaNameWithoutEventAndVersion_NamesTheFile(string fileName)
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("event-schemas");
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, fileName), "{}", TestContext.Current.CancellationToken);

        try
        {
            // Act
            var generate = () => EventRecordGenerator.GenerateAsync(folder.FullName, TestContext.Current.CancellationToken);

            // Assert
            await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{fileName}*");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
