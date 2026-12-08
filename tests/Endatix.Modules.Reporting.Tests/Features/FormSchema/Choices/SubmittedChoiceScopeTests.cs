using Endatix.Modules.Reporting.Features.FormSchema.Choices;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema.Choices;

/// <summary>
/// Where the definition a submission was made on has a question (#1770): the root, or the loop a column's path names,
/// with loops keyed as the columns key them (<c>valueName</c>, else <c>name</c>).
/// </summary>
public sealed class SubmittedChoiceScopeTests
{
    // A root checkbox, a loop stored under its valueName holding a nested loop, a sibling loop, and a dynamic panel
    // without a loopSource.
    private const string DEFINITION = """
        {"pages":[{"name":"p1","elements":[
          {"type":"checkbox","name":"rootPerks","choices":["1"]},
          {"type":"checkbox","name":"stores","choices":["south"]},
          {"type":"panel","name":"group","elements":[{"type":"checkbox","name":"groupedPerks","choices":["1"]}]},
          {"type":"paneldynamic","name":"storeLoop","valueName":"storeAnswers","loopSource":["stores"],"templateElements":[
            {"type":"checkbox","name":"shelves","choices":["1"]},
            {"type":"checkbox","name":"aisles","choices":["north"]},
            {"type":"paneldynamic","name":"aisleLoop","loopSource":["aisles"],"templateElements":[
              {"type":"checkbox","name":"aislePerks","choices":["1"]}]}]},
          {"type":"paneldynamic","name":"brandLoop","loopSource":["stores"],"templateElements":[
            {"type":"checkbox","name":"brandPerks","choices":["1"]}]},
          {"type":"paneldynamic","name":"visits","templateElements":[
            {"type":"checkbox","name":"visitPerks","choices":["1"]}]}]}]}
        """;

    // Each path names its loops by the key a column's loop segment carries.
    public static TheoryData<string, string[], bool> Positions() => new()
    {
        { "rootPerks", [], true },
        { "groupedPerks", [], true },
        { "rootPerks", ["storeAnswers"], false },
        { "shelves", ["storeAnswers"], true },
        { "shelves", [], false },
        { "shelves", ["brandLoop"], false },
        { "shelves", ["storeLoop"], false },
        { "aislePerks", ["storeAnswers", "aisleLoop"], true },
        { "aislePerks", ["storeAnswers"], false },
        { "aislePerks", ["aisleLoop"], false },
        { "brandPerks", ["brandLoop"], true },
        { "brandPerks", ["storeAnswers"], false },
        { "visitPerks", [], false },
        { "visitPerks", ["visits"], true },
    };

    [Theory]
    [MemberData(nameof(Positions))]
    public void HasQuestionAt_ComparesTheLoopPath(string question, string[] loops, bool expected)
    {
        // Arrange
        var submitted = CopyDefinition.QuestionsIn(DEFINITION)!;
        var path = loops.Select(loop => new LoopSegment(loop, "itemValue", "any")).ToList();

        // Act
        var has = submitted.Choices.HasQuestionAt(path, question);

        // Assert
        has.Should().Be(expected);
    }
}
