using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Endatix.Api.Endpoints.WebHooks;
using Endatix.Api.Setup;
using Endatix.Api.Tests.Setup;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Api.Tests.Endpoints.WebHooks;

[Collection(nameof(ApiDocsHostCollection))]
public sealed class FormWebHookBindingTests
{
    private const string URL = "https://registered.example/fixture";
    private readonly IIdGenerator<long> _ids = Substitute.For<IIdGenerator<long>>();

    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("formId", HttpStatusCode.OK)]
    [InlineData("url", HttpStatusCode.BadRequest)]
    public async Task Post_FormTest_BindsOnlyRouteAndConfiguredSelectors(string? extraField, HttpStatusCode expected)
    {
        // Arrange
        await using var host = await ApiDocsHost.StartWithPipelineAsync((app, _) => Configure(app), Register,
            [typeof(TestFormDestination), typeof(FormWebHookTestValidator)]);
        using var client = host.CreateClient();
        var key = WebHookEndpointKey.Of(URL);
        var body = new Dictionary<string, string> { ["eventName"] = "form_created", ["destinationKey"] = key };
        if (extraField is not null)
        {
            body.Add(extraField, extraField == "url" ? "https://other.example" : "999");
        }

        // Act
        using var response = await client.PostAsJsonAsync("/api/forms/52/webhooks/test", body, TestContext.Current.CancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(expected, SafeDiagnostic(json));
        if (expected == HttpStatusCode.OK)
        {
            json.GetProperty("scope").GetString().Should().Be("form");
            json.GetProperty("outcome").GetString().Should().Be("disabled");
            json.GetProperty("destinationKey").GetString().Should().Be(key);
        }
        _ids.DidNotReceive().CreateId();
    }

    private static string SafeDiagnostic(JsonElement response)
    {
        var fields = response.TryGetProperty("fields", out var errors)
            ? string.Join(",", errors.EnumerateObject().Select(p => p.Name)) : "none";
        var code = response.TryGetProperty("errorCode", out var value) ? value.GetString() : "none";
        return $"fields={fields}; errorCode={code}";
    }

    private static void Configure(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimNames.Permission, Actions.Forms.Edit)], "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.UseEndatixApi(o => { o.UseExceptionHandler = false; o.UseCors = false; o.Docs.Enabled = false; });
    }

    private void Register(IServiceCollection services)
    {
        services.AddAuthentication();
        services.AddAuthorization();
        var caller = Substitute.For<ICurrentUserAuthorizationService>();
        caller.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser("19", 71, [], [Actions.Forms.Edit])));
        var forms = Substitute.For<IRepository<Form>>();
        var form = DisabledForm();
        forms.FirstOrDefaultAsync(Arg.Is<FormSpecifications.ByIdForTenant>(spec => spec.IsSatisfiedBy(form)), Arg.Any<CancellationToken>())
            .Returns(form);
        services.AddSingleton(caller);
        services.AddSingleton(forms);
        services.AddSingleton(Substitute.For<IRepository<Core.Entities.TenantSettings>>());
        services.AddSingleton(_ids);
        services.AddScoped<WebHookEventConfigReader>();
        services.AddHttpClient<WebHookSampleSender>().ConfigurePrimaryHttpMessageHandler(() => new NoNetwork());
        services.AddScoped<ConfiguredWebHookTest>();
    }

    private static Form DisabledForm()
    {
        var form = Form.Create(52, new FormCreateArgs(71, "Fixture"));
        var config = new WebHookConfiguration();
        config.Events.Add("FormCreated", new() { IsEnabled = false, WebHookEndpoints = [new() { Url = URL }] });
        form.UpdateWebHookSettings(config);
        return form;
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("A disabled event must not reach the transport.");
    }
}
