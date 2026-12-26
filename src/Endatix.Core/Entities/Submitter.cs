using System.Globalization;
using Ardalis.GuardClauses;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Core.Entities;

/// <summary>
/// Represents a submitter of a submission.
/// </summary>
public sealed class Submitter : TenantEntity, IAggregateRoot
{
    public static class UniqueConstraints
    {
        public const string AppUserPerTenant = "IX_Submitters_TenantId_AuthProvider_AppUserId";
        public const string ExternalSubjectPerTenant = "IX_Submitters_TenantId_AuthProvider_ExternalSubjectId";
    }

    /// <summary>The provider of a submitter that a trusted integration names, rather than a signed-in account.</summary>
    public const string INTEGRATION_PROVIDER = "Integration";

    private Submitter() { } // For EF Core

    private Submitter(
        long tenantId,
        string authProvider,
        string? externalSubjectId,
        string? displayId,
        long? appUserId,
        string? profileJson,
        DateTimeOffset lastSeenAt)
        : base(tenantId)
    {
        Guard.Against.NullOrWhiteSpace(authProvider);

        AuthProvider = authProvider;
        ExternalSubjectId = NormalizeOptional(externalSubjectId);
        DisplayId = NormalizeOptional(displayId);
        AppUserId = appUserId;
        ProfileJson = NormalizeOptional(profileJson);
        LastSeenAt = lastSeenAt.UtcDateTime;
    }

    public string AuthProvider { get; private set; } = null!;
    public string? ExternalSubjectId { get; private set; }
    public string? DisplayId { get; private set; }
    public long? AppUserId { get; private set; }
    public string? ProfileJson { get; private set; }
    public DateTime LastSeenAt { get; private set; }

    /// <summary>
    /// The id a signed-in person's response stored in <see cref="Submission.SubmittedBy"/> before 0.7.0, when
    /// submitter records did not exist; <see langword="null"/> for a person an integration names.
    /// </summary>
    public string? AccountId => AccountIdOf(AuthProvider, AppUserId, ExternalSubjectId);

    /// <inheritdoc cref="AccountId"/>
    public static string? AccountIdOf(string authProvider, long? appUserId, string? externalSubjectId) =>
        authProvider == INTEGRATION_PROVIDER ? null : appUserId?.ToString(CultureInfo.InvariantCulture) ?? externalSubjectId;

    public static Submitter Create(
        long tenantId,
        string authProvider,
        string? externalSubjectId,
        string? displayId,
        long? appUserId,
        string? profileJson,
        DateTimeOffset lastSeenAt) =>
        new(
            tenantId,
            authProvider,
            externalSubjectId,
            displayId,
            appUserId,
            profileJson,
            lastSeenAt);

    public void Refresh(string? displayId, string? profileJson, DateTimeOffset lastSeenAt)
    {
        DisplayId = NormalizeOptional(displayId);
        ProfileJson = NormalizeOptional(profileJson);
        LastSeenAt = lastSeenAt.UtcDateTime;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
