using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public partial class BackgroundJobsOptionsTests
{
    [Fact]
    public void Validate_ConfiguredRetryDelayOfZero_FailsNamingItsKey()
    {
        // Arrange
        var options = Bind(new() { ["JobTypes:X:RetryDelaysSeconds:0"] = "5", ["JobTypes:X:RetryDelaysSeconds:1"] = "0" });
        var validator = new BackgroundJobsOptionsValidator(DeclaredDefaults.None);

        // Act
        var result = validator.Validate(Options.DefaultName, options);

        // Assert
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(FullKey("JobTypes:X:RetryDelaysSeconds:1"));
    }

    [Fact]
    public void Validate_DeclaredRetryDelayOverADay_FailsNamingTheEntryAndItsSource()
    {
        // Arrange
        var validator = new BackgroundJobsOptionsValidator(
            DeclaredDefaults.For(new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 86401] }, "X"));

        // Act
        var result = validator.Validate(Options.DefaultName, Bind(new()));

        // Assert
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(FullKey("JobTypes:X:RetryDelaysSeconds:1"))
            .And.Contain("declared in code").And.Contain("86401");
    }

    [Theory]
    [InlineData(true, true, new[] { 7, 70 })]
    [InlineData(false, true, new[] { 5, 300 })]
    [InlineData(false, false, null)]
    public void ResolvePolicy_RetryDelays_ConfiguredReplaceDeclaredElseNone(
        bool configured, bool declared, int[]? expectedSeconds)
    {
        // Arrange
        var options = Bind(configured
            ? new() { ["JobTypes:X:RetryDelaysSeconds:0"] = "7", ["JobTypes:X:RetryDelaysSeconds:1"] = "70" }
            : new());
        var defaults = declared ? new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 300] } : null;

        // Act
        var policy = options.ResolvePolicy("X", defaults);

        // Assert
        policy.RetryDelays?.Select(delay => (int)delay.TotalSeconds).Should().Equal(expectedSeconds);
        (policy.RetryDelays is null).Should().Be(expectedSeconds is null);
    }

    [Fact]
    public void ResolvePolicy_EmptyConfiguredRetryDelays_KeepsTheDeclaredDelays()
    {
        // Arrange
        var options = new BackgroundJobsOptions();
        options.JobTypes["X"] = new BackgroundJobTypeOptions { RetryDelaysSeconds = [] };
        var defaults = new BackgroundJobTypeDefaults { RetryDelaysSeconds = [5, 300] };

        // Act
        var policy = options.ResolvePolicy("X", defaults);

        // Assert
        policy.RetryDelays.Should().NotBeNull();
        policy.RetryDelays!.Select(delay => (int)delay.TotalSeconds).Should().Equal(5, 300);
    }
}
