using System.Text.Json;
using Endatix.Api;
using Endatix.Api.Infrastructure;
using Endatix.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Endatix.Api.Infrastructure.ResultExtensions;

namespace Endatix.Api.Tests.Infrastructure;

public class EndatixExceptionHandlerTests
{
    [Fact]
    public async Task TryHandleAsync_WritesGeneric500ProblemJson_WithoutExceptionMessage()
    {
        // Arrange
        const string secretMessage = "Secret DB connection string leaked";
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/api/forms";
        httpContext.TraceIdentifier = "trace-exception";
        httpContext.Response.Body = new MemoryStream();

        var handler = new EndatixExceptionHandler(NullLogger<EndatixExceptionHandler>.Instance);
        var exception = new InvalidOperationException(secretMessage);

        // Act
        bool handled = await handler.TryHandleAsync(httpContext, exception, TestContext.Current.CancellationToken);

        // Assert
        handled.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        httpContext.Response.ContentType.Should().StartWith(HttpConstants.ContentType.ProblemDetails);

        httpContext.Response.Body.Seek(0, SeekOrigin.Begin);
        using var document = await JsonDocument.ParseAsync(
            httpContext.Response.Body,
            cancellationToken: TestContext.Current.CancellationToken);
        JsonElement root = document.RootElement;

        root.GetProperty("status").GetInt32().Should().Be(500);
        root.GetProperty("title").GetString().Should().Be(ResultTitles.INTERNAL_SERVER_ERROR);
        root.GetProperty("detail").GetString().Should().Be(ResultTitles.INTERNAL_SERVER_ERROR);
        root.GetProperty("detail").GetString().Should().NotContain(secretMessage);
        root.GetProperty("instance").GetString().Should().Be("/api/forms");
        root.GetProperty("traceId").GetString().Should().Be("trace-exception");
    }

    [Theory]
    [InlineData("api/forms/{formId}/submissions/by-token/{submissionToken}", "/api/forms/12/submissions/by-token/")]
    [InlineData("api/forms/{formId}/submissions/by-access-token/{token}", "/api/forms/12/submissions/by-access-token/")]
    [InlineData("api/forms/{formId}/audience/links/{token}/redeem", "/api/forms/12/audience/links/")]
    public async Task TryHandleAsync_RouteWithCredentialInPath_KeepsItOutOfTheLogAndTheInstance(string pattern, string pathPrefix)
    {
        // Arrange
        const string credential = "s3cr3t-value-0123456789abcdef";
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = pathPrefix + credential + (pattern.EndsWith("redeem", StringComparison.Ordinal) ? "/redeem" : string.Empty);
        httpContext.Response.Body = new MemoryStream();
        httpContext.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0, null, null));
        var logger = new CapturingLogger<EndatixExceptionHandler>();
        var handler = new EndatixExceptionHandler(logger);

        // Act
        await handler.TryHandleAsync(httpContext, new InvalidOperationException("boom"), TestContext.Current.CancellationToken);

        // Assert
        logger.Messages.Should().ContainSingle().Which.Should().NotContain(credential);
        httpContext.Response.Body.Seek(0, SeekOrigin.Begin);
        using var document = await JsonDocument.ParseAsync(
            httpContext.Response.Body,
            cancellationToken: TestContext.Current.CancellationToken);
        document.RootElement.GetProperty("instance").GetString().Should().NotContain(credential);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    /// <summary>
    /// Deliberate: the boundary is a safety net, not a status mapper. A domain exception that opted into
    /// <see cref="IEndUserSafeError"/> still gets an opaque 500 here, because reaching the boundary means
    /// a handler failed to convert it to a <c>Result</c> - a defect a tidy 4xx would hide.
    /// </summary>
    [Fact]
    public async Task TryHandleAsync_WithSafeDomainError_StillWritesGeneric500()
    {
        // Arrange
        const string domainMessage = "A data list cannot have more than 25 cultures.";
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/api/data-lists/1/items";
        httpContext.Response.Body = new MemoryStream();
        var handler = new EndatixExceptionHandler(NullLogger<EndatixExceptionHandler>.Instance);

        // Act
        await handler.TryHandleAsync(
            httpContext,
            new DomainRuleException(domainMessage),
            TestContext.Current.CancellationToken);

        // Assert
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);

        httpContext.Response.Body.Seek(0, SeekOrigin.Begin);
        using var document = await JsonDocument.ParseAsync(
            httpContext.Response.Body,
            cancellationToken: TestContext.Current.CancellationToken);

        var detail = document.RootElement.GetProperty("detail").GetString();
        detail.Should().Be(ResultTitles.INTERNAL_SERVER_ERROR);
        detail.Should().NotContain(domainMessage);
    }

    [Fact]
    public async Task TryHandleAsync_WhenResponseHasStarted_ReturnsFalse()
    {
        // Arrange
        var httpContext = new DefaultHttpContext();
        httpContext.Response.Body = new MemoryStream();
        httpContext.Features.Set<IHttpResponseFeature>(new StartedHttpResponseFeature());

        var handler = new EndatixExceptionHandler(NullLogger<EndatixExceptionHandler>.Instance);

        // Act
        bool handled = await handler.TryHandleAsync(
            httpContext,
            new Exception("after start"),
            TestContext.Current.CancellationToken);

        // Assert
        handled.Should().BeFalse();
    }

    private sealed class StartedHttpResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted => true;
        public void OnStarting(Func<object, Task> callback, object state) { }
        public void OnCompleted(Func<object, Task> callback, object state) { }
    }
}
