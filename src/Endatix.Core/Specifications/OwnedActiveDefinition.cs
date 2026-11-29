using System.Linq.Expressions;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

internal static class OwnedActiveDefinition
{
    internal static Expression<Func<Form, bool>> Exists { get; } = form =>
        form.ActiveDefinition != null && !form.ActiveDefinition.IsDeleted && form.ActiveDefinition.Id == form.ActiveDefinitionId &&
        form.ActiveDefinition.FormId == form.Id && form.ActiveDefinition.TenantId == form.TenantId;

    // Keep the ownership check inside the provider's expression. Invoking a compiled
    // delegate here instead would require materializing the form and survey.
    internal static Expression<Func<Form, T>> Project<T>(Expression<Func<Form, bool, T>> fields)
    {
        var form = Expression.Parameter(typeof(Form), "owner");
        var body = Expression.Invoke(fields, form, Expression.Invoke(Exists, form));
        return Expression.Lambda<Func<Form, T>>(body, form);
    }
}
