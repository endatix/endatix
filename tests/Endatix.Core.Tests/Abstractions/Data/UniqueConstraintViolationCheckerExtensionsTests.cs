using Endatix.Core.Abstractions.Data;

namespace Endatix.Core.Tests.Abstractions.Data;

public sealed class UniqueConstraintViolationCheckerExtensionsTests
{
    private const string ConstraintName = "IX_Imports_Unfinished";
    private static readonly InvalidOperationException SaveFailure = new("save failed");

    [Theory]
    [InlineData("IX_Imports_Unfinished")]
    [InlineData("ix_imports_unfinished")]
    public void IsViolationOf_WithTheNamedConstraint_ReturnsTrue(string reportedName)
    {
        // Arrange
        var checker = CheckerReporting(new UniqueConstraintViolationResult(true, reportedName, null));

        // Act
        var matched = checker.IsViolationOf(SaveFailure, ConstraintName);

        // Assert
        matched.Should().BeTrue();
    }

    [Fact]
    public void IsViolationOf_WithAnotherConstraint_ReturnsFalse()
    {
        // Arrange
        var checker = CheckerReporting(new UniqueConstraintViolationResult(true, "IX_Members_Identifier", null));

        // Act
        var matched = checker.IsViolationOf(SaveFailure, ConstraintName);

        // Assert
        matched.Should().BeFalse();
    }

    [Fact]
    public void IsViolationOf_WhenNotAUniqueViolation_ReturnsFalse()
    {
        // Arrange
        var checker = CheckerReporting(new UniqueConstraintViolationResult(false, ConstraintName, null));

        // Act
        var matched = checker.IsViolationOf(SaveFailure, ConstraintName);

        // Assert
        matched.Should().BeFalse();
    }

    private static IUniqueConstraintViolationChecker CheckerReporting(UniqueConstraintViolationResult result)
    {
        var checker = Substitute.For<IUniqueConstraintViolationChecker>();
        checker.AnalyzeUniqueConstraint(SaveFailure).Returns(result);
        return checker;
    }
}
