using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

/// <summary>Signs each warning of a publication check so a publish request can prove the editor reviewed exactly that warning,
/// on exactly that frozen draft. A key alone never grants consent.</summary>
internal static class PublicationWarningReview
{
    internal const int VERSION = 1;
    private static readonly string _version = "v" + VERSION.ToString(CultureInfo.InvariantCulture);
    private static readonly byte[] _signingDomain = Encoding.UTF8.GetBytes("endatix:publication-warning-review:" + _version);

    internal static FormCheckReport Issue(FormPublication publication, FormCheckReport report, ReadOnlySpan<byte> signingKey)
    {
        if (signingKey.Length < 32 && report.Findings.Any(NeedsToken))
        {
            throw new InvalidOperationException("Publication warning reviews require a configured signing key.");
        }
        var scope = new ReviewScope(publication.TenantId, publication.FormId, publication.DraftVersion, publication.ContentHash,
            publication.BaselineToken);
        return WithAmbiguityCheck(Scoped(report, scope, HMACSHA256.HashData(signingKey, _signingDomain)));
    }

    private static FormCheckReport Scoped(FormCheckReport report, ReviewScope scope, byte[] key) => report with
    {
        DraftVersion = scope.DraftVersion.ToString(CultureInfo.InvariantCulture),
        ContentHash = scope.ContentHash,
        BaselineToken = scope.Baseline,
        Findings = report.Findings
            .Select(finding => finding with { ReviewToken = NeedsToken(finding) ? Token(scope, key, finding) : null })
            .ToArray(),
        ConsentPolicyVersion = VERSION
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

    private static bool NeedsToken(FormCheckFinding finding) => !finding.Blocking && finding.RequiresAck;

    // Two warnings with one key but different content would let one proof cover both. Block instead.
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

    private static string Token(ReviewScope scope, byte[] key, FormCheckFinding finding)
    {
        var material = JsonSerializer.SerializeToElement(new
        {
            version = VERSION,
            scope,
            finding = new { finding.Key, finding.Code, finding.Severity, finding.Blocking, finding.RequiresAck, finding.Origin, finding.Path },
            message = finding.Message,
            data = finding.Data
        });
        return _version + "." + Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(CanonicalJson.Write(material))));
    }

    private sealed record ReviewScope(long Tenant, long Form, long DraftVersion, string ContentHash, string? Baseline);
}
