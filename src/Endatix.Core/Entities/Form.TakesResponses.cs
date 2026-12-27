using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Endatix.Core.Specifications.Common;

namespace Endatix.Core.Entities;

public partial class Form
{
    /// <summary>
    /// The one rule for whether a form takes new responses: it is turned on, it has a live version, and it was published
    /// at least once. Every read that lets a respondent in uses it, so a later condition, such as a closing date, goes here.
    /// </summary>
    /// <remarks>The reads that resume or edit an existing response check <see cref="IsEnabled"/> alone.</remarks>
    [Experimental("ENDATIX0009")]
    public static Expression<Func<Form, bool>> TakesResponsesRule { get; } =
        FormDefinition.IsNeverPublished.Of((Form form) => form.ActiveDefinition!)
            .Into((Form form, bool isNeverPublished) => form.IsEnabled && form.ActiveDefinition != null && !isNeverPublished);

    private static readonly Func<Form, bool> _takesResponses = TakesResponsesRule.Compile();

    /// <summary>The <see cref="TakesResponsesRule"/> for a form that is loaded with its <see cref="ActiveDefinition"/>.</summary>
    [Experimental("ENDATIX0009")]
    public bool TakesResponses => _takesResponses(this);
}
