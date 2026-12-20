#pragma warning disable ENDATIX0010
using System.Text.Json;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Api.Setup;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Api.Tests.Setup;

public sealed partial class ApiDocsTests
{
    [Fact]
    public async Task Draft_diff_change_schema_describes_the_optional_values_and_anchors()
    {
        // Arrange
        await using var host = await ApiDocsHost.StartWithPipelineAsync(
            (app, _) => app.UseEndatixApi(options =>
            {
                options.UseExceptionHandler = false;
                options.UseCors = false;
            }),
            services => services.AddSingleton(Substitute.For<IMediator>()),
            [typeof(GetDiff)]);
        using var client = host.CreateClient();

        // Act
        using var document = JsonDocument.Parse(
            await client.GetStringAsync(new Uri(DOCUMENT_PATH, UriKind.Relative), TestContext.Current.CancellationToken));

        // Assert
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var change = schemas.GetProperty("SurveyChange");
        change.TryGetProperty("required", out _).Should().BeFalse();
        var properties = change.GetProperty("properties");
        foreach (var name in new[] { "before", "after", "predecessorBefore", "predecessorAfter" })
        {
            properties.GetProperty(name).GetProperty("nullable").GetBoolean().Should().BeTrue(name);
        }
    }
}
