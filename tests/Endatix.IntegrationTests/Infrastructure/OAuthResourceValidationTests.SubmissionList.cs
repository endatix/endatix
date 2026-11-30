using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Submissions;
using Endatix.Core.UseCases.Submissions.ListByFormId;
using MediatR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Endatix.IntegrationTests.Infrastructure;

public sealed partial class OAuthResourceValidationTests
{
    [Fact]
    public async Task Submission_read_discloses_answers_metadata_and_available_submitter_identity_without_a_respondent_credential()
    {
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            var account = AuthorizationData.ForAuthenticatedUser("17", 42, [], ["access.apps.api", "submissions.view"]);
            await using var app = Host(directory, new(Account: account));
            var row = new SubmissionDto(91, false, """{"answer":"fixture"}""", 73, 74, 1, null, null, DateTime.UtcNow, null,
                """{"source":"fixture"}""", "new", "99", 99, "fixture-display", """{"name":"Fixture Person"}""", false);
            app.Services.GetRequiredService<IMediator>().Send(Arg.Is<ListByFormIdQuery>(q => q.FormId == 73), Arg.Any<CancellationToken>())
                .Returns(Result.Success(Paged<SubmissionDto>.FromPage(1, 10, 1, [row])));
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, _resource,
                t => t.Claims = new Dictionary<string, object> { ["scope"] = "submissions:read", ["tid"] = "42" }));
            var page = await client.GetFromJsonAsync<JsonElement>("/api/forms/73/submissions", ct);
            AssertFields(page, "page pageSize totalRecords totalPages items");
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            AssertListItem(item, row);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static void AssertListItem(JsonElement item, SubmissionDto row)
    {
        AssertFields(item, "id formId formDefinitionId isComplete jsonData metadata currentPage token completedAt startedAt " +
            "createdAt modifiedAt status submittedBy submitterId submitterDisplayId submitterProfile isTestSubmission collectionStatus");
        Assert.Equal(JsonValueKind.Null, item.GetProperty("token").ValueKind);
        Assert.Equal(row.JsonData, item.GetProperty("jsonData").GetString());
        Assert.Equal(row.Metadata, item.GetProperty("metadata").GetString());
        Assert.Equal("99", item.GetProperty("submitterId").GetString());
        Assert.Equal("99", item.GetProperty("submittedBy").GetString());
        Assert.Equal("fixture-display", item.GetProperty("submitterDisplayId").GetString());
        Assert.Equal("Fixture Person", item.GetProperty("submitterProfile").GetProperty("name").GetString());
    }

    private static void AssertFields(JsonElement value, string fields) =>
        Assert.Equal(fields.Split(' ').Order(), value.EnumerateObject().Select(field => field.Name).Order());
}
