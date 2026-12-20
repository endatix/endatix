namespace Endatix.Core.Infrastructure.Logging;

/// <summary>
/// Marks a request property whose value the request log writes as is. Request logging writes only IDs and
/// non-text scalars by default; strings and complex types log their type name. Use this on a string identifier
/// (a slug, a role name, a locale code) or on a string limited to a fixed set of codes (a status code, a permission),
/// so the log still names what the request acts on.
/// On a record, the log writes every member through the record's generated <c>ToString</c>, so mark only a record
/// that holds identifiers alone. <see cref="SensitiveAttribute"/> on the same property wins.
/// Never use it on a property that can carry user content such as answers, names or free text.
/// <example>
/// <code>
/// public sealed record GetFolderBySlugQuery([property: LogValue] string Slug) : IQuery&lt;Result&lt;FolderDto&gt;&gt;;
/// </code>
/// </example>
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class LogValueAttribute : Attribute;
