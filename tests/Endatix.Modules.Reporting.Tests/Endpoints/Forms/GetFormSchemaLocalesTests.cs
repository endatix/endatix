using Endatix.Core.Abstractions;
using Endatix.Modules.Reporting.Data;
using Endatix.Modules.Reporting.Endpoints.Forms;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Endatix.Modules.Reporting.Persistence;
using Endatix.Modules.Reporting.Tests.Features.Rebuilds;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Endpoints.Forms;

public sealed class GetFormSchemaLocalesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();
    private readonly IFormSchemaRepository _schemas = Substitute.For<IFormSchemaRepository>();
    private readonly ITenantContext _tenantContext = Substitute.For<ITenantContext>();

    public GetFormSchemaLocalesTests()
    {
        _tenantContext.TenantId.Returns(RebuildTestDb.TENANT_ID);
    }

    [Fact]
    public void Configure_GetsTheLocalesRoute()
    {
        // Arrange
        var endpoint = Factory.Create<GetFormSchemaLocales>(_schemas, Substitute.For<IReportingDbContext>(), _tenantContext);

        // Act
        endpoint.Configure();

        // Assert
        endpoint.Definition.Routes.Should().Equal("forms/{formId}/reporting/locales");
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheSchemaIsMissing_Returns404()
    {
        // Arrange
        await using var db = _store.Open();
        var endpoint = Factory.Create<GetFormSchemaLocales>(_schemas, db, _tenantContext);

        // Act
        var response = await endpoint.ExecuteAsync(new GetFormSchemaLocalesRequest { FormId = RebuildTestDb.FORM_ID }, Ct);

        // Assert
        response.Result.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsTheLocalesAndTheRebuildReadiness()
    {
        // Arrange
        _schemas.GetByFormIdAsync(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, Arg.Any<CancellationToken>())
            .Returns(new FormSchemaEntity(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, 1, "{}", "{}", """["default","es"]"""));
        var running = await _store.AddAsync(RebuildTestDb.New(), Ct);
        await using var db = _store.Open();
        var endpoint = Factory.Create<GetFormSchemaLocales>(_schemas, db, _tenantContext);

        // Act
        var response = await endpoint.ExecuteAsync(new GetFormSchemaLocalesRequest { FormId = RebuildTestDb.FORM_ID }, Ct);

        // Assert
        var ok = response.Result.Should().BeOfType<Ok<GetFormSchemaLocalesResponse>>().Subject;
        ok.Value!.Locales.Should().Equal("default", "es");
        ok.Value.Rebuild.Should().Be(new RebuildReadiness(RebuildReadiness.Running, running.Id, 0));
    }
}
