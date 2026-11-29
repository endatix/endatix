using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Api.Tests.Endpoints.FormDefinitions;

internal static class LegacyDefinitionTestContext
{
    internal static void Configure(DefaultHttpContext context)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Endatix:Forms:DefinitionDeprecationUtc"] = "2020-01-01T00:00:00Z"
        }).Build();
        context.RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider();
    }
}
