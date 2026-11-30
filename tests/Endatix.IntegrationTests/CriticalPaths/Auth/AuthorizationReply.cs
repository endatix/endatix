using Microsoft.Extensions.Primitives;

namespace Endatix.IntegrationTests;

internal sealed class AuthorizationReply
{
    internal string? Code { get; private init; }
    internal string? Error { get; private init; }
    internal string Diagnostic { get; private init; } = "";

    internal static AuthorizationReply Parse(Dictionary<string, StringValues> parameters)
    {
        var hasCode = parameters.TryGetValue("code", out var code);
        var hasError = parameters.TryGetValue("error", out var error);
        Assert.True(hasCode != hasError, "Expected exactly one of code or error.");
        if (hasCode)
        {
            Assert.False(parameters.ContainsKey("error_description") || parameters.ContainsKey("error_uri"));
            Assert.True(code.Count == 1 && !string.IsNullOrWhiteSpace(code[0]), "Expected one nonempty code.");
            return new() { Code = code[0] };
        }
        Assert.True(error.Count == 1 && !string.IsNullOrWhiteSpace(error[0]), "Expected one nonempty error.");
        return new() { Error = error[0], Diagnostic = DescribeError(error[0], parameters.ContainsKey("error_description")) };
    }

    private static string DescribeError(string? error, bool hasDescription)
    {
        // Never echo the redirect or free-text parameters: either may contain a credential.
        var diagnostic = error switch
        {
            "access_denied" or "invalid_request" or "invalid_scope" or "invalid_target" or "server_error" => error,
            _ => "other OAuth error"
        };
        return diagnostic + (hasDescription ? " (description supplied)" : "");
    }
}
