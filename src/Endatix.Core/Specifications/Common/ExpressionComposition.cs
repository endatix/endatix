using System.Linq.Expressions;

namespace Endatix.Core.Specifications.Common;

/// <summary>Builds one expression from two, so that a rule is written once and still runs in the database.</summary>
internal static class ExpressionComposition
{
    /// <summary>The <paramref name="rule"/> about a part, asked of the whole that <paramref name="part"/> reads it from.</summary>
    public static Expression<Func<TWhole, TResult>> Of<TWhole, TPart, TResult>(
        this Expression<Func<TPart, TResult>> rule,
        Expression<Func<TWhole, TPart>> part) =>
        Expression.Lambda<Func<TWhole, TResult>>(Replace(rule.Body, rule.Parameters[0], part.Body), part.Parameters);

    /// <summary>
    /// A projection that also uses what <paramref name="rule"/> says about the same row, as its second argument.
    /// </summary>
    public static Expression<Func<TRow, TResult>> Into<TRow, TValue, TResult>(
        this Expression<Func<TRow, TValue>> rule,
        Expression<Func<TRow, TValue, TResult>> projection)
    {
        var row = projection.Parameters[0];
        var value = Replace(rule.Body, rule.Parameters[0], row);
        return Expression.Lambda<Func<TRow, TResult>>(Replace(projection.Body, projection.Parameters[1], value), row);
    }

    private static Expression Replace(Expression body, ParameterExpression from, Expression to) => new Replacer(from, to).Visit(body);

    private sealed class Replacer(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
