namespace Endatix.Core.Abstractions.Data;

/// <summary>
/// Matches a save failure to one named unique index.
/// </summary>
public static class UniqueConstraintViolationCheckerExtensions
{
    /// <summary>
    /// True when <paramref name="exception"/> is a unique violation of the index named <paramref name="constraintName"/>,
    /// compared without regard to case, since providers report the name as the database folds it.
    /// </summary>
    public static bool IsViolationOf(
        this IUniqueConstraintViolationChecker checker,
        Exception exception,
        string constraintName)
    {
        UniqueConstraintViolationResult violation = checker.AnalyzeUniqueConstraint(exception);
        return violation.IsUniqueConstraintViolation
            && string.Equals(violation.ConstraintName, constraintName, StringComparison.OrdinalIgnoreCase);
    }
}
