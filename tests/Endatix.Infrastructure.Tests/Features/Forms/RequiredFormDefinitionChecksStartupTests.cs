using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Features.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Features.Forms;

public sealed class RequiredFormDefinitionChecksStartupTests
{
    [Fact]
    public async Task StartAsync_RequiredCheckMissing_StopsTheHost()
    {
        var services = new ServiceCollection().AddSingleton(new RequiredFormDefinitionCheck("column/duplicate-key"));
        await using var provider = services.BuildServiceProvider();
        var startup = new RequiredFormDefinitionChecksStartup(provider.GetRequiredService<IServiceScopeFactory>());

        var start = () => startup.StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*column/duplicate-key*");
        await startup.StopAsync(TestContext.Current.CancellationToken);
    }
}
