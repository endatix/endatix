using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Features.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Features.Forms;

public sealed class RequiredFormDefinitionChecksStartupTests
{
    private const string REQUIRED = "column/duplicate-key";

    [Fact]
    public async Task StartAsync_RequiredCheckMissing_StopsTheHost()
    {
        var services = new ServiceCollection().AddSingleton(new RequiredFormDefinitionCheck(REQUIRED));
        await using var provider = services.BuildServiceProvider();

        var start = () => new RequiredFormDefinitionChecksStartup(services, provider).StartAsync(TestContext.Current.CancellationToken);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{REQUIRED}*");
    }

    [Fact]
    public async Task StartAsync_RequiredSingletonRegistered_StartsWithoutBuildingScopedChecks()
    {
        var services = new ServiceCollection()
            .AddSingleton(new RequiredFormDefinitionCheck(REQUIRED))
            .AddSingleton<IFormDefinitionCheck, RequiredCheck>()
            .AddScoped<IFormDefinitionCheck, UnbuildableCheck>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var startup = new RequiredFormDefinitionChecksStartup(services, provider);

        await startup.StartAsync(TestContext.Current.CancellationToken);
        await startup.StopAsync(TestContext.Current.CancellationToken);
    }

    private sealed class RequiredCheck : IFormDefinitionCheck
    {
        public string Code => REQUIRED;
        public FormCheckStage Stage => FormCheckStage.Draft;
        public Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FormCheckFinding>>([]);
    }

    private sealed class UnbuildableCheck : IFormDefinitionCheck
    {
        public UnbuildableCheck() => throw new InvalidOperationException("A scoped check must not be built at start.");
        public string Code => "scoped/check";
        public FormCheckStage Stage => FormCheckStage.Draft;
        public Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FormCheckFinding>>([]);
    }
}
