using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Logging;
using FastEndpoints;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using NSubstitute;

namespace Endatix.Api.Tests.Infrastructure;

public class RequestTelemetryPathTests
{
    private const string SECRET = "s3cr3t-value-0123456789abcdef";

    [Theory]
    [InlineData("api/forms/{formId}/submissions/by-token/{submissionToken}", "/api/forms/12/submissions/by-token/" + SECRET, "/api/forms/12/submissions/by-token/{submissionToken}")]
    [InlineData("api/forms/{formId}/submissions/by-access-token/{token}", "/api/forms/12/submissions/by-access-token/" + SECRET, "/api/forms/12/submissions/by-access-token/{token}")]
    [InlineData("api/forms/{formId}/audience/links/{token}/redeem", "/api/forms/12/audience/links/" + SECRET + "/redeem", "/api/forms/12/audience/links/{token}/redeem")]
    [InlineData("api/forms/{formId}", "/api/forms/12", "/api/forms/12")]
    public void Masked_RouteWithCredentialParameter_ReplacesOnlyTheCredentialSegment(string pattern, string path, string expected)
    {
        var context = ContextFor(path, pattern);

        RequestTelemetryPath.Masked(context).Should().Be(expected);
    }

    [Theory]
    [InlineData("api/forms/{formId}/submissions/by-token/{submissionToken}", "/api/forms/12/submissions/by-token/ab/cd", "/api/forms/12/submissions/by-token/{redacted}")]
    [InlineData("api/forms/{formId}/submissions/by-token/{submissionToken}", "/api/forms/12/submissions/by-token/" + SECRET + "/", "/api/forms/12/submissions/by-token/{submissionToken}/")]
    [InlineData("api/files/{**fileToken}", "/api/files/ab/cd/ef", "/api/files/{fileToken}")]
    [InlineData("api/{**path}", "/api/forms/1/submissions/by-token/" + SECRET, "/api/forms/1/submissions/by-token/{redacted}")]
    [InlineData("api/files/{id}.{fileToken}", "/api/files/7." + SECRET, "/api/files/{fileToken}")]
    public void Masked_RouteShapesThatBreakPositionalMatching_StillHideTheSecret(string pattern, string path, string expected)
    {
        var context = ContextFor(path, pattern);

        var masked = RequestTelemetryPath.Masked(context);

        masked.Should().Be(expected);
        masked.Should().NotContain(SECRET);
    }

    [Fact]
    public void Template_MatchedRoute_ReturnsTheRoutePatternWithALeadingSlash()
    {
        var context = ContextFor(
            "/api/forms/12/submissions/by-token/" + SECRET,
            "api/forms/{formId}/submissions/by-token/{submissionToken}");

        RequestTelemetryPath.Template(context)
            .Should().Be("/api/forms/{formId}/submissions/by-token/{submissionToken}");
    }

    [Theory]
    [InlineData("/api/forms/12/submissions/by-token/" + SECRET + "/extra", "/api/forms/12/submissions/by-token/{redacted}/extra")]
    [InlineData("/api/forms/12/submissions/by-access-token/" + SECRET, "/api/forms/12/submissions/by-access-token/{redacted}")]
    [InlineData("/api/forms/12/audience/links/" + SECRET + "/redeem", "/api/forms/12/audience/links/{redacted}/redeem")]
    [InlineData("/api/unknown/path", "/api/unknown/path")]
    public void Masked_UnmatchedRequest_MasksTheSegmentAfterAKnownCredentialMarker(string path, string expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;

        RequestTelemetryPath.Masked(context).Should().Be(expected);
        RequestTelemetryPath.Template(context).Should().Be(expected);
    }

    [Fact]
    public void Masked_ExceptionHandlerHasClearedTheEndpoint_UsesTheEndpointItRecorded()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/forms/12/submissions/by-token/" + SECRET;
        var feature = Substitute.For<IExceptionHandlerFeature>();
        feature.Endpoint.Returns(EndpointFor("api/forms/{formId}/submissions/by-token/{submissionToken}"));
        context.Features.Set(feature);

        RequestTelemetryPath.Masked(context)
            .Should().Be("/api/forms/12/submissions/by-token/{submissionToken}");
    }

    [Theory]
    [InlineData("api/forms/{formId}/links/{accessToken}", "/api/forms/12/links/" + SECRET + "/", "/api/forms/12/links/{accessToken}/")]
    [InlineData("api/files/{shareToken}", "/api/files/" + SECRET + "/", "/api/files/{shareToken}/")]
    public void Masked_RouteWithoutAMarkerAndATrailingSlash_MasksByPosition(string pattern, string path, string expected)
    {
        var context = ContextFor(path, pattern);

        RequestTelemetryPath.Masked(context).Should().Be(expected);
    }

    [Fact]
    public void Masked_OptionalParameterOmitted_KeepsTheRouteNameAndHidesTheValueOfTheOthers()
    {
        var context = ContextFor("/api/files/" + SECRET, "api/files/{shareToken}/{variant?}");
        context.Request.RouteValues["shareToken"] = SECRET;

        var masked = RequestTelemetryPath.Masked(context);

        masked.Should().Be("/api/files/{shareToken}");
    }

    [Fact]
    public void Masked_PathShiftedByAnEncodedSlash_MasksTheRouteValueEverywhere()
    {
        var context = ContextFor("/api/files/a/b/prefix", "api/files/{shareToken}/prefix");
        context.Request.RouteValues["shareToken"] = "a/b";

        var masked = RequestTelemetryPath.Masked(context);

        masked.Should().Be("/api/files/{shareToken}/prefix");
    }

    [Fact]
    public void Masked_SensitivePropertyWithoutTokenInItsName_IsMaskedByItsRouteName()
    {
        var context = ContextFor("/api/forms/12/links/" + SECRET, "api/forms/{formId}/links/{code}", typeof(CodeRequest));

        RequestTelemetryPath.Masked(context).Should().Be("/api/forms/12/links/{code}");
    }

    [Fact]
    public void Masked_SensitivePropertyRenamedByBindFrom_IsMaskedByTheBoundName()
    {
        var context = ContextFor("/api/forms/12/links/" + SECRET, "api/forms/{formId}/links/{pass}", typeof(CodeRequest));

        RequestTelemetryPath.Masked(context).Should().Be("/api/forms/12/links/{pass}");
    }

    [Fact]
    public void Masked_RouteWithoutSensitiveProperties_StillUsesTheNameRule()
    {
        var context = ContextFor("/api/forms/12/links/" + SECRET, "api/forms/{formId}/links/{shareToken}", typeof(PlainRequest));

        RequestTelemetryPath.Masked(context).Should().Be("/api/forms/12/links/{shareToken}");
    }

    [Fact]
    public void SensitiveNames_SameRequestType_ReturnsTheCachedSet()
    {
        var first = RequestTelemetryPath.SensitiveNames(typeof(CodeRequest));
        var second = RequestTelemetryPath.SensitiveNames(typeof(CodeRequest));

        second.Should().BeSameAs(first);
        first.Should().BeEquivalentTo(["Code", "Passphrase", "pass"]);
    }

    private sealed class CodeRequest
    {
        public long FormId { get; set; }

        [Sensitive(SensitivityType.Secret)]
        public string? Code { get; set; }

        [Sensitive(SensitivityType.Secret)]
        [BindFrom("pass")]
        public string? Passphrase { get; set; }
    }

    private sealed class PlainRequest
    {
        public string? Name { get; set; }
    }

    private static DefaultHttpContext ContextFor(string path, string pattern, Type? requestType = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.SetEndpoint(EndpointFor(pattern, requestType));
        return context;
    }

    private static RouteEndpoint EndpointFor(string pattern, Type? requestType = null) =>
        new(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0, requestType is null ? null : new EndpointMetadataCollection(new EndpointDefinition(typeof(object), requestType, typeof(object))), null);
}
