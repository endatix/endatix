using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_disabled_commit_delivery_preserves_an_already_live_version_and_does_not_publish_it_twice()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var stage = new PausedFollowUp();
        await using var enabled = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.ConfigureTestServices(s => s.AddSingleton<IFormPublicationStage>(stage));
        });
        await using var disabled = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "false"));
        using var client = enabled.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        try
        {
            var committed = await stage.Committed.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
            using var scope = disabled.Services.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>("FormPublicationCommit");
            var payload = JsonSerializer.Serialize(new { formId = committed.FormId, id = committed.Id });
            var delivery = new BackgroundJobContext(1, handler.JobType, committed.TenantId, payload, 1);
            Assert.False((await handler.ExecuteAsync(delivery, Cancellation)).IsSuccess);
            Assert.False((await handler.ExecuteAsync(delivery, Cancellation)).IsSuccess);
        }
        finally
        {
            stage.Release.TrySetResult();
        }
        var terminal = await PollAsync(client, accepted.Headers.Location!);
        Assert.Equal("failed", terminal.GetProperty("status").GetString());
        Assert.Equal("published", terminal.GetProperty("outcome").GetString());
        Assert.Equal(2, terminal.GetProperty("definitionNumber").GetInt32());
        Assert.Equal(JsonValueKind.String, terminal.GetProperty("committedAt").ValueKind);
        using var read = enabled.Services.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, (await db.Forms.FindAsync([FormId(form)], Cancellation))!.Revision);
        Assert.Equal(1, await db.OutboxMessages.CountAsync(e => e.EventType == "form.definition.updated", Cancellation));
    }

    private sealed class PausedFollowUp : IFormPublicationStage
    {
        public PublicationPhase Phase => PublicationPhase.AfterCommit;
        public int Order => 1;
        internal TaskCompletionSource<FormPublication> Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken)
        {
            Committed.TrySetResult(publication);
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return Result<FormCheckReport?>.Success(null);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publication_failure_is_terminal_and_preserves_only_an_already_committed_version(bool afterCommit)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.ConfigureTestServices(services =>
            {
                if (afterCommit)
                {
                    services.AddScoped<IFormPublicationStage, FailedFollowUp>();
                }
                else
                {
                    services.Remove(services.Single(d => d.ImplementationType?.Name == "PublicationExportNameCheck"));
                }
            });
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);

        // Act
        using var accepted = await StartAsync(client, form);
        var result = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("failureReason").GetString()));
        Assert.Equal(afterCommit, result.TryGetProperty("committedAt", out var at) && at.ValueKind == JsonValueKind.String);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(afterCommit ? 2 : 1, (await db.Forms.FindAsync([FormId(form)], Cancellation))!.Revision);
        Assert.Equal(afterCommit ? 1 : 0, await db.OutboxMessages.CountAsync(m => m.EventType == "form.definition.updated", Cancellation));
    }

    private sealed class FailedFollowUp : IFormPublicationStage
    {
        public PublicationPhase Phase => PublicationPhase.AfterCommit;
        public int Order => 1;

        public Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken) =>
            throw new DbUpdateConcurrencyException("Unrelated stage concurrency failure");
    }
}
