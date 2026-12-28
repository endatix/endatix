using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Endatix.Core.Specifications.Common;

namespace Endatix.Core.Entities;

public partial class Form
{
    /// <summary>The rule for a form that was published at least once: it has a live version that respondents could get.</summary>
    internal static Expression<Func<Form, bool>> IsPublishedRule { get; } =
        FormDefinition.IsNeverPublished.Of((Form form) => form.ActiveDefinition!)
            .Into((Form form, bool isNeverPublished) => form.ActiveDefinition != null && !isNeverPublished);

    /// <summary>
    /// The one rule for whether a form takes new responses: it is turned on, it has a live version, and it was published
    /// at least once. Every read that lets a new respondent in uses it.
    /// </summary>
    /// <remarks>
    /// <see cref="IsEnabled"/> is what a person decided when they closed or opened the form. A quota or a schedule never
    /// changes it; a schedule adds its own condition here instead, or it would reopen a form that was closed on purpose.
    /// Handlers that change an existing response check <see cref="IsEnabled"/> alone. The access check before them uses
    /// this rule, so a later condition that must let people finish, such as a closing date, needs its own check there.
    /// </remarks>
    [Experimental("ENDATIX0009")]
    public static Expression<Func<Form, bool>> TakesResponsesRule { get; } =
        IsPublishedRule.Into((Form form, bool isPublished) => form.IsEnabled && isPublished);

    private static readonly Func<Form, bool> _takesResponses = TakesResponsesRule.Compile();

    /// <summary>The <see cref="TakesResponsesRule"/> for a form that is loaded with its <see cref="ActiveDefinition"/>.</summary>
    [Experimental("ENDATIX0009")]
    public bool TakesResponses => _takesResponses(this);
}
