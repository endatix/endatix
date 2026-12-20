namespace Endatix.Modules.Jobs.Tests.Architecture;

/// <summary>
/// A host that serves no product API, such as a jobs-only worker, must be able to load the Jobs package.
/// </summary>
public sealed class JobsAssemblyReferencesTests
{
    [Fact]
    public void JobsAssembly_References_DoesNotIncludeEndatixApi()
    {
        // Arrange
        var jobsAssembly = typeof(JobsModule).Assembly;

        // Act
        var referenced = jobsAssembly.GetReferencedAssemblies().Select(name => name.Name);

        // Assert
        referenced.Should().NotContain("Endatix.Api");
    }
}
