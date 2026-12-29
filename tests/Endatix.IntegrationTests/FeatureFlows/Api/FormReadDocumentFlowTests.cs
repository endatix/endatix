using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;
using NJsonSchema;
using NSwag;
using NSwag.AspNetCore;

namespace Endatix.IntegrationTests.FeatureFlows.Api;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
public sealed class FormReadDocumentFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string READ_REF = "#/components/schemas/FormReadModel";
    private const string BASE_REF = "#/components/schemas/FormModel";
    private static readonly string[] _readFields = ["activeNumber", "publishedAt", "publishedBy", "hasUnpublishedChanges", "draftModifiedAt"];

    [Theory]
    [InlineData("put", true)]
    [InlineData("patch", true)]
    [InlineData("delete", true)]
    [InlineData("get", false)]
    public async Task Draft_routes_document_their_precondition_headers(string method, bool write)
    {
        // Arrange
        using var client = fixture.CreateClient();

        // Act
        var root = await client.GetFromJsonAsync<JsonElement>("/swagger/alpha-version/swagger.json", TestContext.Current.CancellationToken);
        var operation = root.GetProperty("paths").GetProperty("/api/forms/{formId}/draft").GetProperty(method);
        var headers = operation.TryGetProperty("parameters", out var parameters)
            ? parameters.EnumerateArray().Where(p => p.GetProperty("in").GetString() == "header").Select(p => p.GetProperty("name").GetString()).ToArray()
            : [];

        // Assert
        if (write)
        {
            Assert.Contains("if-match", headers);
            Assert.Contains("if-draft-baseline", headers);
            Assert.Equal(method == "delete", headers.Contains("if-live-target"));
            Assert.True(operation.GetProperty("responses").GetProperty("412").GetProperty("headers").TryGetProperty("ETag", out _));
        }
        else
        {
            Assert.Empty(headers);
        }
        var responses = operation.GetProperty("responses");
        Assert.True(responses.GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
        Assert.True(responses.GetProperty("503").GetProperty("headers").TryGetProperty("Retry-After", out _));
    }

    [Fact]
    public async Task Documents_describe_the_read_fields_only_on_form_detail_and_page_items()
    {
        // Arrange
        using var client = fixture.CreateClient();
        var registrations = fixture.Factory.Services.GetServices<OpenApiDocumentRegistration>().ToArray();

        // Act & Assert
        Assert.NotEmpty(registrations);
        foreach (var registration in registrations)
        {
            var url = $"/swagger/{registration.DocumentName}/swagger.json";
            var root = await client.GetFromJsonAsync<JsonElement>(url, TestContext.Current.CancellationToken);
            var paths = root.GetProperty("paths");
            var schemas = root.GetProperty("components").GetProperty("schemas");
            Assert.Equal(READ_REF, ResponseSchema(paths.GetProperty("/api/forms/{formId}").GetProperty("get")).GetProperty("$ref").GetString());
            var list = ResponseSchema(paths.GetProperty("/api/forms").GetProperty("get")).GetProperty("$ref").GetString()!;
            AssertPage(schemas.GetProperty(list.Split('/')[^1]));
            AssertReadModel(schemas);
            AssertWriteModels(paths);
            var dependencies = paths.GetProperty("/api/data-lists/{dataListId}/forms").GetProperty("get");
            Assert.Equal(BASE_REF, ResponseSchema(dependencies).GetProperty("items").GetProperty("$ref").GetString());
        }
    }

    private static JsonElement ResponseSchema(JsonElement operation) => operation.GetProperty("responses").GetProperty("200")
        .GetProperty("content").GetProperty("application/json").GetProperty("schema");

    private static void AssertWriteModels(JsonElement paths)
    {
        var create = paths.GetProperty("/api/forms").GetProperty("post").GetProperty("responses").GetProperty("201");
        Assert.Equal("#/components/schemas/CreateFormResponse", create.GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString());
        var form = paths.GetProperty("/api/forms/{formId}");
        Assert.Equal("#/components/schemas/UpdateFormResponse", ResponseSchema(form.GetProperty("put")).GetProperty("$ref").GetString());
        Assert.Equal("#/components/schemas/PartialUpdateFormResponse", ResponseSchema(form.GetProperty("patch")).GetProperty("$ref").GetString());
    }

    private static void AssertPage(JsonElement schema)
    {
        var fields = schema.GetProperty("properties");
        foreach (var key in new[] { "page", "pageSize", "totalRecords", "totalPages" })
        {
            Assert.Equal("integer", fields.GetProperty(key).GetProperty("type").GetString());
        }
        var items = fields.GetProperty("items");
        Assert.Equal("array", items.GetProperty("type").GetString());
        Assert.Equal(READ_REF, items.GetProperty("items").GetProperty("$ref").GetString());
    }

    private static void AssertReadModel(JsonElement schemas)
    {
        var common = schemas.GetProperty("FormModel");
        Assert.False(common.TryGetProperty("discriminator", out _));
        var baseFields = common.GetProperty("properties");
        Assert.Equal("string", baseFields.GetProperty("id").GetProperty("type").GetString());
        var read = schemas.GetProperty("FormReadModel");
        var fields = read.GetProperty("properties");
        Assert.All(baseFields.EnumerateObject(), field => Assert.True(fields.TryGetProperty(field.Name, out _)));
        var required = read.GetProperty("required").EnumerateArray().Select(key => key.GetString()).ToArray();
        Assert.All(_readFields, field => Assert.Contains(field, required));
        AssertField(fields.GetProperty("activeNumber"), "integer", nullable: true);
        AssertField(fields.GetProperty("publishedAt"), "string", nullable: true);
        Assert.Equal("date-time", fields.GetProperty("publishedAt").GetProperty("format").GetString());
        AssertField(fields.GetProperty("publishedBy"), "string", nullable: true);
        AssertField(fields.GetProperty("hasUnpublishedChanges"), "boolean", nullable: false);
        AssertField(fields.GetProperty("draftModifiedAt"), "string", nullable: true);
        AssertField(fields.GetProperty("publishedByName"), "string", nullable: true);
        Assert.DoesNotContain("publishedByName", required);
        Assert.False(baseFields.TryGetProperty("publishedByName", out _));
        Assert.False(fields.TryGetProperty("publicationState", out _));
        Assert.False(fields.TryGetProperty("awaitsFirstPublish", out _));
        Assert.All(_readFields, field => Assert.False(baseFields.TryGetProperty(field, out _)));
    }

    private static void AssertField(JsonElement field, string type, bool nullable)
    {
        Assert.Equal(type, field.GetProperty("type").GetString());
        Assert.Equal(nullable, field.TryGetProperty("nullable", out var flag) && flag.GetBoolean());
    }

    [Fact]
    public async Task Generated_response_schemas_accept_actual_detail_and_list_payloads()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var client = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: ct);
        using var created = await client.PostAsJsonAsync("/api/forms", new { name = "Schema fixture", isEnabled = true, formDefinitionJsonData = "{}" }, ct);
        created.EnsureSuccessStatusCode();
        var form = await created.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.All(_readFields, field => Assert.False(form.TryGetProperty(field, out _)));

        // Act
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/forms/{form.GetProperty("id").GetString()}", ct);
        var list = await client.GetFromJsonAsync<JsonElement>("/api/forms?search=Schema%20fixture", ct);

        // Assert
        foreach (var result in new[] { detail, Assert.Single(list.GetProperty("items").EnumerateArray()) })
        {
            Assert.Equal(form.GetProperty("id").GetString(), result.GetProperty("id").GetString());
            Assert.Equal(form.GetProperty("activeDefinitionId").GetString(), result.GetProperty("activeDefinitionId").GetString());
        }
        var json = await client.GetStringAsync("/swagger/alpha-version/swagger.json", ct);
        var document = await OpenApiDocument.FromJsonAsync(json, ct);
        AssertSchemaAccepts(document, "/api/forms/{formId}", detail);
        AssertSchemaAccepts(document, "/api/forms", list);
    }

    private static void AssertSchemaAccepts(OpenApiDocument document, string path, JsonElement payload)
    {
        var schema = document.Paths[path]["get"].Responses["200"].Content["application/json"].Schema;
        Assert.Empty(schema.ActualSchema.Validate(payload.GetRawText(), SchemaType.OpenApi3));
    }
}
