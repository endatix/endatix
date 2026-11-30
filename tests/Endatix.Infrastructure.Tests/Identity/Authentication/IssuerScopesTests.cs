using System.Buffers.Text;
using System.Text.Json;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.Extensions.Primitives;
using OpenIddict.Abstractions;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public class IssuerScopesTests
{
    [Theory]
    [InlineData("forms:read forms:read")]
    [InlineData("Forms:read")]
    [InlineData("forms:write")]
    [InlineData(" forms:read")]
    [InlineData("forms:read ")]
    [InlineData("forms:read  offline_access")]
    [InlineData("forms:read\toffline_access")]
    [InlineData("forms:read,offline_access")]
    public void Parse_MalformedOrUnregisteredScope_Refuses(string text) => Assert.Null(IssuerScopes.Parse(text));

    [Fact]
    public void FromRequest_RepeatedScopeParameter_RefusesBeforeNormalization()
    {
        var request = new OpenIddictRequest(new Dictionary<string, StringValues>
        {
            ["scope"] = new StringValues(["forms:read", "forms:read"])
        });
        Assert.Null(IssuerScopes.FromRequest(request));
    }

    [Fact]
    public void FromRequest_AllRegisteredScopes_PreservesTheCompleteWireValue()
    {
        var names = IssuerScopes.Products.Prepend("offline_access").ToArray();
        var request = new OpenIddictRequest(new Dictionary<string, StringValues>
        {
            ["scope"] = string.Join(' ', names)
        });
        Assert.Equal(names, IssuerScopes.FromRequest(request)?.Names.ToArray());
    }

    [Theory]
    [InlineData("", "{}", true)]
    [InlineData("offline_access", """{"scope":"offline_access"}""", true)]
    [InlineData("forms:read offline_access", """{"scope":"offline_access forms:read"}""", true)]
    [InlineData("forms:read", "{}", false)]
    [InlineData("forms:read", """{"scope":["forms:read"]}""", false)]
    [InlineData("forms:read", """{"scope":"forms:read","scp":"forms:read"}""", false)]
    [InlineData("forms:read", """{"scope":"forms:read forms:read"}""", false)]
    public void MatchesIssuedResponse_InspectsTheAccessTokenWireShape(string approved, string payload, bool expected)
    {
        var grant = IssuerScopes.Parse(approved)!;
        var response = new OpenIddictResponse
        {
            AccessToken = "header." + Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(payload)) + ".signature",
            RefreshToken = grant.Renewal ? "renewal" : null
        };
        Assert.Equal(expected, grant.MatchesIssuedResponse(response));
        response.RefreshToken = grant.Renewal ? null : "renewal";
        Assert.False(grant.MatchesIssuedResponse(response));
    }

    [Fact]
    public void Digest_ReviewedRenewal_IsDistinctFromLegacyAndOtherGrants()
    {
        const string token = "controlled-generation";
        var reviewed = LoginSession.Digest(token, "offline_access");
        Assert.NotEqual(LoginSession.Digest(token), reviewed);
        Assert.NotEqual(LoginSession.Digest(token, "forms:read offline_access"), reviewed);
        Assert.Equal(LoginSession.Digest(token, "offline_access"), reviewed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("offline_access")]
    [InlineData("webhooks:test forms:read")]
    [InlineData("webhooks:test offline_access forms:read")]
    public void Response_ReviewedSubset_UsesAnArrayEvenWhenEmpty(string text)
    {
        var request = IssuerScopes.Parse("webhooks:test offline_access submissions:write forms:read")!;
        var approved = IssuerScopes.Parse(text)!;
        Assert.True(request.IsOrderedSubset(approved));
        var response = new OpenIddictResponse();
        approved.WriteResponse(response);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            response.WriteTo(writer);
        }

        using var wire = JsonDocument.Parse(buffer.ToArray());
        Assert.Equal(approved.Names, wire.RootElement.GetProperty("endatix_granted_scopes").EnumerateArray().Select(v => v.GetString()));
        if (text.Length == 0)
        {
            Assert.False(wire.RootElement.TryGetProperty("scope", out _));
        }
        else
        {
            Assert.Equal(text, wire.RootElement.GetProperty("scope").GetString());
        }
    }

    [Fact]
    public void ScopeOrder_IsBoundOnDecisionButNotUsedAsAuthorization()
    {
        var requested = IssuerScopes.Parse("webhooks:test forms:read")!;
        var reversed = IssuerScopes.Parse("forms:read webhooks:test")!;
        Assert.False(requested.IsOrderedSubset(reversed));
        Assert.True(requested.SameMembers(reversed.Names));
        IssuerScopes.CheckResponseWriter();
    }
}
