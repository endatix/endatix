using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>An anonymous recovery request is answered the same way whatever the state of the account behind it.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class AccountRecoveryResponseFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string NEW_PASSWORD = "Changed-" + SEED_PASSWORD;
    private const string UNKNOWN_EMAIL = "nobody-here@example.com";

    [Fact]
    public async Task Reset_answers_alike_for_an_unknown_account_an_unconfirmed_account_and_a_wrong_code()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var confirmed = world.Tenants[0].Creator;
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();
        var code = ResetCode("a-code-that-was-never-issued");

        // Act
        var unknown = await ResetAsync(client, UNKNOWN_EMAIL, code, ct);
        var unconfirmedAccount = await ResetAsync(client, unconfirmed.Email, code, ct);
        var wrongCode = await ResetAsync(client, confirmed.Email, code, ct);
        var undecodableCode = await ResetAsync(client, confirmed.Email, "not*base64*at*all", ct);
        var undecodableCodeUnknown = await ResetAsync(client, UNKNOWN_EMAIL, "not*base64*at*all", ct);
        var anotherAccountsCode = await IssueResetCodeAsync(world, confirmed.Id, ct);
        var codeOfAnotherAccount = await ResetAsync(client, world.Tenants[0].PlatformAdmin.Email, anotherAccountsCode, ct);
        var codeOfAnotherAccountUnknown = await ResetAsync(client, UNKNOWN_EMAIL, anotherAccountsCode, ct);

        // Assert
        Assert.Equal(400, wrongCode.Status);
        Assert.Contains("\"errorCode\":\"invalid_token\"", wrongCode.Body);
        Assert.Contains("Invalid reset code or token expired", wrongCode.Body);
        Assert.Equal(wrongCode, unknown);
        Assert.Equal(wrongCode, codeOfAnotherAccount);
        Assert.Equal(wrongCode, codeOfAnotherAccountUnknown);
        Assert.Equal(wrongCode, unconfirmedAccount);
        Assert.Equal(wrongCode, undecodableCode);
        Assert.Equal(wrongCode, undecodableCodeUnknown);
    }

    [Fact]
    public async Task Reset_with_a_live_code_still_succeeds()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var creator = world.Tenants[0].Creator;
        using var client = world.AnonymousClient();
        var code = await IssueResetCodeAsync(world, creator.Id, ct);

        // Act
        var answer = await ResetAsync(client, creator.Email, code, ct);

        // Assert
        Assert.Equal(200, answer.Status);
    }

    [Fact]
    public async Task Forgot_answers_alike_for_an_unknown_account_and_an_unconfirmed_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();

        // Act
        var unconfirmedAccount = await PostAsync(client, "/api/account/forgot-password", new { email = unconfirmed.Email }, ct);
        var unknown = await PostAsync(client, "/api/account/forgot-password", new { email = UNKNOWN_EMAIL }, ct);

        // Assert
        Assert.Equal(200, unknown.Status);
        Assert.Equal(unknown, unconfirmedAccount);
    }

    [Fact]
    public async Task Resend_verification_answers_alike_for_an_unknown_account_an_unconfirmed_account_and_a_confirmed_one()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();

        // Act
        var confirmed = await PostAsync(client, "/api/auth/send-verification-email", new { email = world.Tenants[0].Creator.Email }, ct);
        var unconfirmedAccount = await PostAsync(client, "/api/auth/send-verification-email", new { email = unconfirmed.Email }, ct);
        var unknown = await PostAsync(client, "/api/auth/send-verification-email", new { email = UNKNOWN_EMAIL }, ct);

        // Assert
        Assert.Equal(200, confirmed.Status);
        Assert.Equal(confirmed, unconfirmedAccount);
        Assert.Equal(confirmed, unknown);
    }

    [Fact]
    public async Task Sign_in_answers_alike_for_an_unknown_account_an_unconfirmed_account_and_a_wrong_password()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await PrepareAsync(ct);
        var unconfirmed = world.Tenants[0].Admin;
        await MarkUnconfirmedAsync(world, unconfirmed.Id, ct);
        using var client = world.AnonymousClient();

        // Act
        var wrongPassword = await PostAsync(client, "/api/auth/login", new { email = world.Tenants[0].Creator.Email, password = "Wrong-" + SEED_PASSWORD }, ct);
        var unconfirmedAccount = await PostAsync(client, "/api/auth/login", new { email = unconfirmed.Email, password = SEED_PASSWORD }, ct);
        var unknown = await PostAsync(client, "/api/auth/login", new { email = UNKNOWN_EMAIL, password = SEED_PASSWORD }, ct);

        // Assert
        Assert.Equal(400, wrongPassword.Status);
        Assert.Equal(wrongPassword, unconfirmedAccount);
        Assert.Equal(wrongPassword, unknown);
    }

    private async Task<IntegrationTestWorld> PrepareAsync(CancellationToken ct) =>
        await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);

    private static Task<Answer> ResetAsync(HttpClient client, string email, string resetCode, CancellationToken ct) =>
        PostAsync(client, "/api/account/reset-password", new { email, resetCode, newPassword = NEW_PASSWORD, confirmPassword = NEW_PASSWORD }, ct);

    private static string ResetCode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    private static async Task<string> IssueResetCodeAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(row => row.Id == userId, ct);
        return ResetCode(await userManager.GeneratePasswordResetTokenAsync(user));
    }

    private static async Task MarkUnconfirmedAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(row => row.Id == userId, ct);
        user.EmailConfirmed = false;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The status and the whole body, less the per-request trace id.</summary>
    private static async Task<Answer> PostAsync(HttpClient client, string route, object body, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(route, body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (JsonNode.Parse(text) is JsonObject json)
        {
            json.Remove("traceId");
            text = json.ToJsonString();
        }

        return new Answer((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, text);
    }

    private sealed record Answer(int Status, string? ContentType, string Body);
}
