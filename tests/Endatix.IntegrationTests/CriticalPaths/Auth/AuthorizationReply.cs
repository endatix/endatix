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
        var diagnostic = error[0] switch
        {
            "access_denied" or "invalid_request" or "invalid_scope" or "invalid_target" or "server_error" => error[0],
            _ => "other OAuth error"
        };
        // Never echo the redirect or free-text parameters: either may contain a credential.
        return new() { Error = error[0], Diagnostic = diagnostic +
            (parameters.ContainsKey("error_description") ? " (description supplied)" : "") };
    }
}
