using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

internal static class PublicationWarningReview
{
    internal const int VERSION = 2;
    private static readonly string _version = "v" + VERSION.ToString(CultureInfo.InvariantCulture);
    private static readonly byte[] _signingDomain = Encoding.UTF8.GetBytes("endatix:publication-warning-review:" + _version);

    internal static FormCheckReport Issue(FormPublication publication, FormCheckReport report, ReadOnlySpan<byte> signingKey)
    {
        if (signingKey.Length < 32 && report.Findings.Any(finding => !finding.Blocking && finding.RequiresAck))
        {
            throw new InvalidOperationException("Publication warning reviews require a configured signing key.");
        }
        var context = new TokenContext(
            new(publication.TenantId, publication.FormId, publication.DraftVersion, publication.ContentHash, publication.BaselineToken),
            HMACSHA256.HashData(signingKey, _signingDomain));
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

    private static string[] AsSet(IEnumerable<string> values) => values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string Token(TokenContext context, FormCheckFinding finding)
    {
        var details = FindingReviewDetails.FromProducer(finding);
        var material = JsonSerializer.SerializeToElement(new
        {
            version = VERSION,
            context.Scope,
            finding = IdentityOf(finding),
            message = details is null ? finding.Message : null,
            data = details?.Material ?? finding.Data,
            formats = details is null ? [] : AsSet(details.Formats.Select(CanonicalJson.Write)),
            group = finding.Group?.Key,
            groupTitle = details is null ? finding.Group?.Title : null,
            affectedLabels = details is null ? AsSet(finding.Group?.Affects ?? []) : []
        });
        return _version + "." + Convert.ToHexStringLower(HMACSHA256.HashData(context.SigningKey, Encoding.UTF8.GetBytes(CanonicalJson.Write(material))));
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
    private sealed record TokenContext(ReviewScope Scope, byte[] SigningKey);
}
