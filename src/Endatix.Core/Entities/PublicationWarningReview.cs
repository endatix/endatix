using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

internal static class PublicationWarningReview
{
    internal const int VERSION = 1;

    internal static FormCheckReport Issue(FormPublication publication, FormCheckReport report, ReadOnlySpan<byte> signingKey)
    {
        if (signingKey.Length < 32 && report.Findings.Any(finding => !finding.Blocking && finding.RequiresAck))
        {
            throw new InvalidOperationException("Publication warning reviews require a configured signing key.");
        }
        var context = new TokenContext(
            new(publication.TenantId, publication.FormId, publication.DraftVersion, publication.ContentHash, publication.BaselineToken),
            GroupImpact(report.Findings), HMACSHA256.HashData(signingKey, "endatix:publication-warning-review:v1"u8));
        var findings = report.Findings.Select(finding => finding with
        {
            ReviewToken = !finding.Blocking && finding.RequiresAck ? Token(context, finding) : null
        }).ToArray();
        return WithAmbiguityCheck(ScopedReport(report, context.Scope, findings));
    }

    private static FormCheckReport ScopedReport(FormCheckReport report, ReviewScope scope, FormCheckFinding[] findings) =>
        report with
        {
            DraftVersion = scope.DraftVersion.ToString(CultureInfo.InvariantCulture),
            ContentHash = scope.ContentHash,
            BaselineToken = scope.Baseline,
            Findings = findings,
            ConsentPolicyVersion = VERSION
        };

    private static FormCheckReport WithAmbiguityCheck(FormCheckReport report)
    {
        if (!report.Findings.GroupBy(f => f.Key, StringComparer.Ordinal)
            .Any(group => group.Select(f => f.ReviewToken).Distinct(StringComparer.Ordinal).Skip(1).Any()))
        {
            return report;
        }
        var blocker = new FormCheckFinding("publication/ambiguous-warning", "publication/ambiguous-warning", "error", true, false,
            "Two different publication warnings have the same key. Review the publication checks before trying again.", new());
        return report with { Findings = [.. report.Findings, blocker], Outcome = "block" };
    }

    private static Dictionary<string, string[]> GroupImpact(IReadOnlyList<FormCheckFinding> findings) =>
        findings.Where(finding => finding.Group is not null).GroupBy(finding => finding.Group!.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => AsSet(group.SelectMany(FormatIdentities)), StringComparer.Ordinal);

    private static IEnumerable<string> FormatIdentities(FormCheckFinding finding) => finding.ReviewDetails is { } details
        ? details.Formats.Select(format => "format:" + CanonicalJson.Write(format))
        : (finding.Group?.Affects ?? []).Select(label => "reported:" + label);

    private static string[] AsSet(IEnumerable<string> values) => values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string Token(TokenContext context, FormCheckFinding finding)
    {
        var material = JsonSerializer.SerializeToElement(new
        {
            version = VERSION,
            context.Scope,
            finding = IdentityOf(finding),
            message = finding.ReviewDetails is null ? finding.Message : null,
            data = finding.ReviewDetails?.Material ?? finding.Data,
            formats = AsSet(FormatIdentities(finding)),
            group = finding.Group?.Key,
            groupTitle = finding.ReviewDetails is null ? finding.Group?.Title : null,
            affected = finding.Group is { } group ? context.AffectedFormats[group.Key] : []
        });
        return "v1." + Convert.ToHexStringLower(HMACSHA256.HashData(context.SigningKey, Encoding.UTF8.GetBytes(CanonicalJson.Write(material))));
    }

    private static object IdentityOf(FormCheckFinding finding) => new
    {
        finding.Key,
        finding.Code,
        finding.Severity,
        finding.Blocking,
        finding.RequiresAck,
        finding.Origin,
        finding.Path
    };

    internal static bool Covers(IReadOnlyList<FormCheckFinding> findings, string? storedProofs)
    {
        var required = findings.Where(finding => finding.RequiresAck).ToArray();
        if (required.Length == 0)
        {
            return true;
        }
        if (storedProofs is null)
        {
            return false;
        }
        var supplied = JsonSerializer.Deserialize<HashSet<AcknowledgedFindingProof>>(storedProofs);
        return supplied is not null && required.All(finding => finding.ReviewToken is { Length: > 0 } token &&
            supplied.Contains(new(finding.Key, token)));
    }

    private sealed record ReviewScope(long Tenant, long Form, long DraftVersion, string ContentHash, string? Baseline);
    private sealed record TokenContext(ReviewScope Scope, Dictionary<string, string[]> AffectedFormats, byte[] SigningKey);
}
