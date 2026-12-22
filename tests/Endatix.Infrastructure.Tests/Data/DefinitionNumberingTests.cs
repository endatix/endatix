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
    [InlineData("- - - 2", "1 4 3 2")]
    [InlineData("- - - 2 -", "1 4 5 2 3")]
    [InlineData("- 3 - 2 -", "1 3 4 2 5")]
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

    [Fact]
    public void Every_form_of_up_to_six_versions_gets_unique_numbers_and_keeps_each_free_shown_one()
    {
        // Act
        var broken = Enumerable.Range(0, 7).SelectMany(SavedRows).Where(saved => !KeepsTheRule(saved))
            .Select(saved => string.Join(' ', saved.Select(n => n?.ToString() ?? "-")));

        // Assert
        broken.Should().BeEmpty();
    }

    private static bool KeepsTheRule(long?[] saved)
    {
        var assigned = DefinitionNumbering.Assign(saved.Select((number, i) => new DefinitionNumbering.Version(i, _start.AddMinutes(i), number)));
        var numbers = assigned.ToDictionary(a => (int)a.Id, a => a.Number);
        var shown = Enumerable.Range(0, saved.Length).Where(i => saved[i] is null).ToDictionary(i => i, i => Shown(saved, i));
        var free = shown.Where(s => !saved.Contains(s.Value) && shown.Values.Count(n => n == s.Value) == 1);
        return numbers.Keys.Order().SequenceEqual(shown.Keys) &&
            numbers.Values.Concat(saved.OfType<long>()).Distinct().Count() == saved.Length &&
            free.All(s => numbers[s.Key] == s.Value);
    }

    // Every row of the given length: each version is unnumbered or holds a number no other version holds.
    private static IEnumerable<long?[]> SavedRows(int length) => length == 0
        ? [[]]
        : SavedRows(length - 1).SelectMany(row => Enumerable.Range(0, 8).Select(n => n == 0 ? (long?)null : n)
            .Where(n => n is null || !row.Contains(n)).Select(n => (long?[])[.. row, n]));

    // As a form read counts it: on from the highest number stored before the version.
    private static long Shown(long?[] saved, int index)
    {
        var highest = saved[..index].Max() ?? 0;
        var from = highest == 0 ? 0 : Array.IndexOf(saved, highest);
        return highest + saved[from..(index + 1)].Count(n => n is null);
    }

    private static IEnumerable<long?> Parse(string row) =>
        row.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => n == "-" ? (long?)null : long.Parse(n));
}
