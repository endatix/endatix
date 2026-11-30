using System.Text.Json;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Endatix.Infrastructure.Data.Config.AppIdentity;

[ApplyConfigurationFor<AppIdentityDbContext>]
internal sealed class OAuthCliRegistration : IEntityTypeConfiguration<OpenIddictEntityFrameworkCoreApplication>
{
    internal const string CLIENT = "endatix-cli";
    internal const string DISPLAY_NAME = "Endatix CLI";

    public void Configure(EntityTypeBuilder<OpenIddictEntityFrameworkCoreApplication> client) =>
        client.HasData(new
        {
            Id = CLIENT,
            ClientId = CLIENT,
            ApplicationType = ApplicationTypes.Native,
            ClientType = ClientTypes.Public,
            ConsentType = ConsentTypes.Explicit,
            DisplayName = DISPLAY_NAME,
            RedirectUris = """["http://127.0.0.1/callback"]""",
            Permissions = JsonSerializer.Serialize(new[] { Permissions.Endpoints.Authorization, Permissions.Endpoints.DeviceAuthorization,
                Permissions.Endpoints.Token, Permissions.Endpoints.Revocation, Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.DeviceCode,
                Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code }.Concat(IssuerScopes.Products.Select(s => Permissions.Prefixes.Scope + s))),
            Requirements = """["ft:pkce"]"""
        });
}
