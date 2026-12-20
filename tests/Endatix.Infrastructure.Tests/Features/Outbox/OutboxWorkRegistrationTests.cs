using Endatix.Infrastructure.Features.Outbox;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.Infrastructure.Tests.Features.Outbox.OutboxWorkTests;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

/// <summary>What one AddOutboxWork call refuses at registration.</summary>
public sealed class OutboxWorkRegistrationTests
{
    [Fact]
    public void AddOutboxWork_SameWorkTwice_Throws()
    {
        // Arrange — a second registration would subscribe its job twice.
        var services = new ServiceCollection();
        services.AddOutboxWork<WorkStub>(Defaults);

        // Act
        var registerAgain = () => services.AddOutboxWork<WorkStub>(Defaults);

        // Assert
        registerAgain.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(typeof(WorkStub).FullName!);
    }
}
