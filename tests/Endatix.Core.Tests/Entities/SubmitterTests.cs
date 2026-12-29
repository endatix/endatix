using Endatix.Core.Entities;

namespace Endatix.Core.Tests.Entities;

public sealed class SubmitterTests
{
    [Fact]
    public void Refresh_WithMissingDisplayIdAndProfile_ClearsExistingValues()
    {
        // Arrange
        var submitter = Submitter.Create(
            tenantId: 1,
            authProvider: "Keycloak",
            externalSubjectId: "external-123",
            displayId: "panelist-123",
            appUserId: null,
            profileJson: """{"department":"sales"}""",
            lastSeenAt: DateTimeOffset.UtcNow);
        var refreshedAt = new DateTimeOffset(2026, 6, 11, 8, 4, 0, TimeSpan.FromHours(3));

        // Act
        submitter.Refresh(null, null, refreshedAt);

        // Assert
        submitter.DisplayId.Should().BeNull();
        submitter.ProfileJson.Should().BeNull();
        submitter.LastSeenAt.Should().Be(refreshedAt.UtcDateTime);
    }

    [Theory]
    [InlineData("Endatix", 42L, "42", "42")]
    [InlineData("Keycloak", null, "subject-1", "subject-1")]
    [InlineData(Submitter.INTEGRATION_PROVIDER, null, "P-123", null)]
    public void AccountId_ByProvider_IsTheIdEarlierResponsesStored(string provider, long? appUserId, string subject, string? expected)
    {
        // Act
        var submitter = Submitter.Create(tenantId: 1, authProvider: provider, externalSubjectId: subject,
            displayId: null, appUserId: appUserId, profileJson: null, lastSeenAt: DateTimeOffset.UtcNow);

        // Assert
        submitter.AccountId.Should().Be(expected);
    }
}
