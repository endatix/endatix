using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("hidden")]
    [InlineData("unavailable")]
    public async Task A_lost_failure_acknowledgement_requires_visible_durable_confirmation(string readback)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var enabled = factory.WithWebHostBuilder(EnableScheduledPublication);
        using var client = enabled.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var location = await StartCheckAsync(client, form);
        var key = (FormId(form), Operation: FormId(location.OriginalString));
        var probe = new FailureReadbackProbe(enabled.Services, readback);
        await using var disabled = factory.WithWebHostBuilder(b =>
        {
            EnableRetryingPublication(b, probe);
            b.UseSetting("Endatix:Forms:PublicationEnabled", "false");
        });

        await Assert.ThrowsAsync<PublicationRetryException>(
            () => DeliverPublicationJobAsync(disabled.Services, key, "FormPublicationCheck"));

        Assert.Equal(key.Operation, probe.CommittedId);
        using var response = await client.GetAsync(location, Cancellation);
        Assert.Equal(readback == "hidden" ? HttpStatusCode.NotFound : HttpStatusCode.OK, response.StatusCode);
        if (response.IsSuccessStatusCode)
        {
            var confirmed = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            Assert.Equal("failed", confirmed.GetProperty("status").GetString());
        }
    }

    private sealed class FailureReadbackProbe(IServiceProvider healthy, string readback) : DbCommandInterceptor, IDbTransactionInterceptor
    {
        internal long CommittedId { get; private set; }

        public async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var receipt = eventData.Context?.ChangeTracker.Entries<FormPublication>()
                .Select(e => e.Entity).SingleOrDefault(p => p.Status == "failed");
            if (receipt is null)
            {
                return;
            }
            CommittedId = receipt.Id;
            if (readback == "hidden")
            {
                await using var scope = healthy.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.FormPublications.Where(p => p.Id == receipt.Id && p.FormId == receipt.FormId && p.TenantId == receipt.TenantId)
                    .ExecuteUpdateAsync(update => update.SetProperty(p => p.IsDeleted, true), cancellationToken);
            }
            throw new TimeoutException("Could not read the commit acknowledgement.");
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (CommittedId > 0 && readback == "unavailable" &&
                command.CommandText.Contains("FailureIntent", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Could not read the publication receipt.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
