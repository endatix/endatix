using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("stage")]
    [InlineData("read")]
    [InlineData("missing")]
    public async Task A_committed_legacy_write_guides_recovery_when_its_receipt_cannot_be_returned(string failure)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableLegacyPublishing(b);
            EnablePublication(b, true);
            b.ConfigureTestServices(s =>
            {
                if (failure == "stage")
                {
                    s.AddScoped<IFormPublicationStage, FailedFollowUp>();
                }
                else
                {
                    ConfigureReceiptReadFailure(s, failure);
                }
            });
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;

        using var response = await client.PutAsJsonAsync(form + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var detail = problem.GetProperty("detail").GetString();
        Assert.Contains("Read the active definition", detail);
        Assert.Contains("do not automatically resend", detail);
        Assert.DoesNotContain(ReceiptReadFailure.DATABASE_ERROR, detail);
        var active = await client.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        Assert.Equal(EDITED, active.GetProperty("jsonData").GetString());
        Assert.Equal((2L, 1, 2, 2L, 2), await PublicationRowsAsync(host.Services, form));
    }

    private static void ConfigureReceiptReadFailure(IServiceCollection services, string failure)
    {
        var fault = new ReceiptReadFailure(failure);
        services.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(fault));
    }

    private sealed class ReceiptReadFailure(string failure) : DbCommandInterceptor, IDbTransactionInterceptor
    {
        internal const string DATABASE_ERROR = "The receipt query lost its connection.";
        private int _completed;

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<FormPublication>().Any(e => e.Entity.Status == "completed") == true)
            {
                Volatile.Write(ref _completed, 1);
            }
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _completed) == 1 && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) &&
                command.CommandText.Contains("FormPublications", StringComparison.Ordinal) && command.CommandText.Contains("JsonData", StringComparison.Ordinal))
            {
                if (failure == "read")
                {
                    throw new TimeoutException(DATABASE_ERROR);
                }
                // Preserve the provider's reader shape while simulating a row disappearing before the final read.
                command.CommandText = $"SELECT * FROM ({command.CommandText}) AS receipt WHERE 1 = 0";
            }
            return ValueTask.FromResult(result);
        }
    }
}
