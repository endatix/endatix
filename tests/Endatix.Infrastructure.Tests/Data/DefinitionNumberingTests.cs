using Endatix.Infrastructure.Data.Repositories;
using FluentAssertions;

namespace Endatix.Infrastructure.Tests.Data;

public sealed class DefinitionNumberingTests
{
    private static readonly DateTime _start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Versions in creation order, "-" for an unnumbered one; the expected numbers are in the same order.
    [Theory]
    [InlineData("", "")]
    [InlineData("- - -", "1 2 3")]
    [InlineData("- 2 -", "1 2 3")]
    [InlineData("- 5 - -", "1 5 6 7")]
    [InlineData("2 - 4 -", "2 3 4 5")]
    [InlineData("- - 2 -", "1 4 2 3")]
    [InlineData("- - - 2", "1 3 4 2")]
    [InlineData("- 1", "2 1")]
    [InlineData("- 3 2 -", "1 3 2 4")]
    [InlineData("1 2 3", "1 2 3")]
    public void Each_unnumbered_version_takes_the_number_it_shows_or_one_after_the_highest(string saved, string expected)
    {
        // Arrange
        var versions = Parse(saved).Select((number, i) => new DefinitionNumbering.Version(i + 1, _start.AddMinutes(i), number)).ToList();

        // Act
        var assigned = DefinitionNumbering.Assign(Enumerable.Reverse(versions)).ToDictionary(a => a.Id, a => a.Number);

        // Assert
        versions.Select(v => v.Number ?? assigned[v.Id]).Should().Equal(Parse(expected).Select(n => n!.Value));
        assigned.Keys.Should().BeEquivalentTo(versions.Where(v => v.Number is null).Select(v => v.Id));
    }

    [Fact]
    public void Versions_created_at_the_same_moment_are_numbered_by_id()
    {
        // Act
        var assigned = DefinitionNumbering.Assign([new(30, _start, null), new(10, _start, null), new(20, _start, 2)]);

        // Assert
        assigned.Should().Equal(new DefinitionNumbering.Assignment(10, 1), new DefinitionNumbering.Assignment(30, 3));
    }

    private static IEnumerable<long?> Parse(string row) =>
        row.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => n == "-" ? (long?)null : long.Parse(n));
}
