using Endatix.Infrastructure.Data.SeedData;

namespace Endatix.Infrastructure.Tests.Data.SeedData;

public class SeedDataReaderTests
{
    private const char NON_BREAKING_SPACE = ' ';

    [Fact]
    public void LoadAll_FormSchemas_UsePlainSpaces()
    {
        var seeds = SeedDataReader.LoadAll().ToList();

        seeds.Should().NotBeEmpty();
        seeds.Where(seed => seed.Definition.JsonSchema.GetRawText().Contains(NON_BREAKING_SPACE))
            .Select(seed => seed.Form.Name)
            .Should().BeEmpty("a non-breaking space joins words, so the Hub cannot wrap the text between them");
    }
}
