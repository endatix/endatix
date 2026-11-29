using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Identity.Authentication;

internal static class LoginSessionClaims
{
    private const string Context = "session_context";
    private const string Client = "client_id";

    internal static void AddTo(List<Claim> claims, LoginSessionBinding? binding)
    {
        if (binding is null)
        {
            return;
        }

        claims.Add(new Claim(JwtRegisteredClaimNames.Sid, binding.SessionId.ToString("D")));
        claims.Add(new Claim(Context, binding.ContextId.ToString("D")));
        claims.Add(new Claim(Client, binding.ClientId));
    }

    internal static Result<AccessTokenSession> Read(JwtPayload payload, AccessTokenSession session)
    {
        if (!payload.ContainsKey(JwtRegisteredClaimNames.Sid))
        {
            return payload.Keys.Any(key => key is Context or Client or "scope" or "azp" or "scp")
                ? Invalid()
                : Result.Success(session);
        }

        if (!ReadId(payload, JwtRegisteredClaimNames.Sid, out var sid) || !ReadId(payload, Context, out var context)
            || !payload.TryGetValue(Client, out var value) || value is not string client || string.IsNullOrWhiteSpace(client))
        {
            return Invalid();
        }

        return Result.Success(session with { Binding = new LoginSessionBinding(sid, context, client) });
    }

    private static bool ReadId(JwtPayload payload, string name, out Guid id)
    {
        payload.TryGetValue(name, out var value);
        return Guid.TryParseExact(value as string, "D", out id) && id != Guid.Empty;
    }

    private static Result<AccessTokenSession> Invalid() => Result.Invalid(new ValidationError("Invalid access token"));
}
