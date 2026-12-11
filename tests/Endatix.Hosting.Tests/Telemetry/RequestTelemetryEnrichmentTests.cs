using System.Diagnostics;
using Endatix.Hosting.Telemetry;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Endatix.Hosting.Tests.Telemetry;

public class RequestTelemetryEnrichmentTests
{
    private const string SECRET = "s3cr3t-value-0123456789abcdef";
    private const string PATTERN = "api/forms/{formId}/submissions/by-token/{submissionToken}";

    [Fact]
    public void OnRequest_BeforeRouting_MasksThePathAndLeavesTheQueryToTheInstrumentation()
    {
        using var activity = StartActivity();
        activity.SetTag("url.path", $"/api/forms/12/submissions/by-token/{SECRET}");
        activity.SetTag("url.query", "Redacted"); // the instrumentation's own redaction
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<EndpointDataSource>(new DefaultEndpointDataSource(
                    new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(PATTERN), 0, null, null)))
                .BuildServiceProvider(),
        };
        context.Request.Path = $"/api/forms/12/submissions/by-token/{SECRET}";
        context.Request.QueryString = new QueryString("?code=123456&email=a@b.com");

        RequestTraceEnrichment.OnRequest(activity, context.Request);
        RequestTraceEnrichment.OnResponse(activity, context.Response);

        activity.GetTagItem("url.query").Should().Be("Redacted");
        AllTagValues(activity).Should().NotContain(value => value.Contains(SECRET) || value.Contains("123456"));
    }

    [Fact]
    public void OnResponse_MatchedRoute_NamesTheRequestByItsTemplate()
    {
        using var activity = StartActivity();
        activity.SetTag("url.path", $"/api/forms/12/submissions/by-token/{SECRET}");
        var context = ContextFor($"/api/forms/12/submissions/by-token/{SECRET}");

        RequestTraceEnrichment.OnResponse(activity, context.Response);

        activity.GetTagItem("url.path").Should().Be("/api/forms/{formId}/submissions/by-token/{submissionToken}");
        AllTagValues(activity).Should().NotContain(value => value.Contains(SECRET));
    }

    [Fact]
    public void Initialize_RequestTelemetry_CarriesTheTemplateAndMaskedUrl()
    {
        var context = ContextFor($"/api/forms/12/submissions/by-token/{SECRET}");
        context.Request.Method = "GET";
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("api.example.test");
        context.Request.QueryString = new QueryString($"?token={SECRET}");
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        var request = new RequestTelemetry
        {
            Name = $"GET /api/forms/12/submissions/by-token/{SECRET}",
            Url = new Uri($"https://api.example.test/api/forms/12/submissions/by-token/{SECRET}?token={SECRET}"),
        };
        request.Context.Operation.Name = request.Name;

        new RequestTelemetryInitializer(accessor).Initialize(request);

        request.Name.Should().Be("GET /api/forms/{formId}/submissions/by-token/{submissionToken}");
        request.Context.Operation.Name.Should().Be(request.Name);
        request.Url.ToString().Should().NotContain(SECRET);
        request.Url.AbsolutePath.Should().Be("/api/forms/12/submissions/by-token/%7BsubmissionToken%7D");
    }

    [Fact]
    public void Initialize_RequestWithoutAHostHeader_StillReplacesTheRawUrl()
    {
        var context = ContextFor($"/api/forms/12/submissions/by-token/{SECRET}");
        context.Request.Method = "GET";
        context.Request.Scheme = "http";
        context.Request.Host = default;
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        var request = new RequestTelemetry { Url = new Uri($"http://x.test/api/forms/12/submissions/by-token/{SECRET}") };

        new RequestTelemetryInitializer(accessor).Initialize(request);

        request.Url.ToString().Should().NotContain(SECRET);
    }

    [Fact]
    public void Initialize_OtherTelemetryOfTheRequest_GetsTheTemplateAsOperationName()
    {
        var context = ContextFor($"/api/forms/12/submissions/by-token/{SECRET}");
        context.Request.Method = "GET";
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        var trace = new TraceTelemetry("hello");
        trace.Context.Operation.Name = $"GET /api/forms/12/submissions/by-token/{SECRET}";

        new RequestTelemetryInitializer(accessor).Initialize(trace);

        trace.Context.Operation.Name.Should().Be("GET /api/forms/{formId}/submissions/by-token/{submissionToken}");
    }

    private static DefaultHttpContext ContextFor(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(PATTERN), 0, null, null));
        return context;
    }

    private static IEnumerable<string> AllTagValues(Activity activity) =>
        activity.TagObjects.Select(tag => tag.Value?.ToString() ?? string.Empty);

    private static Activity StartActivity()
    {
        var source = new ActivitySource("Endatix.Tests.RequestTelemetry");
        var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return source.StartActivity("request")!;
    }
}
