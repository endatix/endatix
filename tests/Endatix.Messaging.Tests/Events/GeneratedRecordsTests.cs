using Endatix.EventContracts;

namespace Endatix.Messaging.Tests.Events;

public sealed class GeneratedRecordsTests
{
    [Fact]
    public Task Generate_CommittedSchemas_MatchesTheCommittedRecords() =>
        AssertInStepAsync(EventContractFiles.SchemaFolder, EventContractFiles.CommittedRecords(),
            "the records must match contracts/events. Run `dotnet run --project tools/EventContracts` from the repository root and commit the result");

    [Fact]
    public Task Generate_FixtureSchemas_MatchesTheFixtureRecords()
    {
        const string FOLDER = "tests/Endatix.Messaging.Tests/Events/Fixtures";
        return AssertInStepAsync(EventContractFiles.FixtureFolder, EventContractFiles.RecordsIn(EventContractFiles.FixtureFolder),
            $"the fixture records must match their schemas. Run `dotnet run --project tools/EventContracts -- {FOLDER} {FOLDER}` from the repository root and commit the result");
    }

    [Fact]
    public async Task Write_FolderHoldsARecordWithoutSchema_LeavesOnlyTheGeneratedRecords()
    {
        // Arrange
        var folder = Directory.CreateTempSubdirectory("event-records");
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "RemovedEventV1.g.cs"), "", TestContext.Current.CancellationToken);

        try
        {
            // Act
            await EventRecordGenerator.WriteAsync(EventContractFiles.SchemaFolder, folder.FullName, TestContext.Current.CancellationToken);

            // Assert
            folder.GetFiles().Select(file => file.Name).Should().BeEquivalentTo(EventContractFiles.CommittedRecords().Keys);
        }
        finally
        {
            folder.Delete(recursive: true);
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

    private static async Task AssertInStepAsync(string schemaFolder, Dictionary<string, string> committed, string howToFix)
    {
        // Act
        var generated = await EventRecordGenerator.GenerateAsync(schemaFolder, TestContext.Current.CancellationToken);

        // Assert
        committed.Keys.Should().BeEquivalentTo(generated.Keys, howToFix);
        foreach (var (file, source) in generated)
        {
            committed[file].Should().Be(source, howToFix);
        }
    }
}
