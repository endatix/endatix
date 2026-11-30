using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Endatix.Infrastructure.Data.Config.AppIdentity;

[ApplyConfigurationFor<AppIdentityDbContext>]
internal sealed class OAuthCliRegistration : IEntityTypeConfiguration<OpenIddictEntityFrameworkCoreApplication>
{
    internal const string CLIENT = "endatix-cli";

    public void Configure(EntityTypeBuilder<OpenIddictEntityFrameworkCoreApplication> client) =>
        client.HasData(new
        {
            Id = CLIENT,
            ClientId = CLIENT,
            ApplicationType = ApplicationTypes.Native,
            ClientType = ClientTypes.Public,
            ConsentType = ConsentTypes.Explicit,
            DisplayName = "Endatix CLI",
            RedirectUris = """["http://127.0.0.1/callback"]""",
            Permissions = """["ept:authorization","ept:token","ept:revocation","gt:authorization_code","gt:refresh_token","rst:code"]""",
            Requirements = """["ft:pkce"]"""
        });
}
