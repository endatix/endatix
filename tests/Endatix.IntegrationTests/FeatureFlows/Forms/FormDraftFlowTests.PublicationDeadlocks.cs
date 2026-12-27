extern alias EndatixWebHost;

using System.Data.Common;
using System.Net;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>
/// Reads of a publication that meet a writer of the same form and publication on SQL Server. Each test controls the
/// order of the locks, because under load alone the collision is too rare to test.
/// </summary>
public sealed partial class FormDraftFlowTests
{
    // A column that a status read selects and the sweep, which reads the same table every second, does not.
    private const string WHOLE_PUBLICATION = "BaselineToken";

    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(false, "{0}")]
    [InlineData(false, "running")]
    [InlineData(true, "{0}")]
    [InlineData(true, "running")]
    public async Task A_status_read_never_deadlocks_with_a_writer(bool snapshots, string route)
    {
        // Arrange: a writer holds the publication, so without snapshots the read waits for it.
        using var editor = await EditorAsync();
        await using var setting = await SnapshotSetting.SetAsync(fixture, snapshots);
        var reader = new FollowedReader();
        await using var host = HostWith(reader);
        using var client = ClientAs(host, editor);
        var (form, key) = await StartedAsync(host.Services, client);
        using var scope = host.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await writer.Database.BeginTransactionAsync(Cancellation);
        await writer.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY HIGH", Cancellation);
        await WriteStatusAsync(writer, key, "checking");

        // Act: the writer then needs the form. If the read held it, the database would end the deadlock by failing the read.
        reader.Follow();
        var read = client.GetAsync(string.Format(null, $"{form}/publications/{route}", key.Id), Cancellation);
        await WaitUntilHeldAsync(fixture.Factory.Services, (reader, read), snapshots);
        await writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE Forms SET Revision=Revision+1 WHERE Id={key.FormId}", Cancellation);
        await transaction.CommitAsync(Cancellation);
        using var answer = await read;

        // Assert
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{answer.StatusCode}: {await answer.Content.ReadAsStringAsync(Cancellation)}");
    }

    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_redelivered_check_stage_never_deadlocks_with_the_live_commit(bool snapshots)
    {
        // Arrange: a writer holds the form, as the live commit does, and has yet to write the publication.
        using var editor = await EditorAsync();
        await using var setting = await SnapshotSetting.SetAsync(fixture, snapshots);
        var reader = new FollowedReader();
        await using var host = HostWith(reader);
        using var client = ClientAs(host, editor);
        var (_, key) = await StartedAsync(host.Services, client);
        using var scope = host.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await WriteStatusAsync(writer, key, "committing");
        await using var transaction = await writer.Database.BeginTransactionAsync(Cancellation);
        await writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE Forms SET Revision=Revision+1 WHERE Id={key.FormId}", Cancellation);
        using var stageScope = host.Services.CreateScope();

        // Act: the stage reaches the held form, then the writer writes the publication.
        reader.Follow();
        var redelivered = stageScope.ServiceProvider.GetRequiredService<PublicationStageDelivery>()
            .RunAsync(new(key, PublicationPhase.BeforeCommit), Cancellation);
        await WaitUntilHeldAsync(fixture.Factory.Services, (reader, redelivered), snapshots);
        await WriteStatusAsync(writer, key, "published");
        await transaction.CommitAsync(Cancellation);

        // Assert
        await redelivered;
    }

    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(1, 1, HttpStatusCode.OK)]
    [InlineData(int.MaxValue, 3, HttpStatusCode.ServiceUnavailable)]
    public async Task A_status_read_the_database_ends_as_a_deadlock_victim_runs_again(int times, int lost, HttpStatusCode expected)
    {
        // Arrange
        using var editor = await EditorAsync();
        var victim = new DeadlockVictim();
        using var logs = new CapturingLoggerProvider();
        await using var host = HostWith(victim).WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ILoggerProvider>(logs)));
        using var client = ClientAs(host, editor);
        var (form, key) = await StartedAsync(host.Services, client);
        victim.Remaining = times;

        // Act
        using var answer = await client.GetAsync($"{form}/publications/{key.Id}", Cancellation);

        // Assert
        Assert.Equal(expected, answer.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK, answer.Headers.RetryAfter is null);
        Assert.Equal(lost, times - victim.Remaining);
        Assert.Equal(expected == HttpStatusCode.OK ? 0 : 1, logs.Entries.Count(e => e.Level == LogLevel.Warning &&
            e.Message.StartsWith($"The status read of publication {key.Id} of form {key.FormId} lost", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Fails an HTTP request's reads of publications as the database fails a deadlock victim, and leaves background reads
    /// alone. Only Npgsql's error can be built in a test.
    /// </summary>
    private sealed class DeadlockVictim : DbCommandInterceptor
    {
        internal int Remaining { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Remaining > 0 && new HttpContextAccessor().HttpContext is not null &&
                command.CommandText.StartsWith("SELECT", StringComparison.Ordinal) &&
                command.CommandText.Contains(WHOLE_PUBLICATION, StringComparison.Ordinal))
            {
                Remaining--;
                throw new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected);
            }
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<(string Form, PublicationKey Key)> StartedAsync(IServiceProvider services, HttpClient client)
    {
        var form = await CreateFormAsync(client);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var id = long.Parse((await AcceptedAsync(accepted)).GetProperty("id").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.FormPublications.Where(p => p.Id == id).Select(p => p.TenantId).SingleAsync(Cancellation);
        return (form, new(tenant, FormId(form), id));
    }

    private static Task<int> WriteStatusAsync(AppDbContext writer, PublicationKey key, string status) =>
        writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE FormPublications SET Status={status} WHERE Id={key.Id}", Cancellation);

    private WebApplicationFactory<EndatixWebHost::Program> HostWith(IInterceptor interceptor) =>
        PublicationHost(jobs: true).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(interceptor))));

    /// <summary>Without snapshots the read has to wait for the writer. With them it must not, so it ends first.</summary>
    private static async Task WaitUntilHeldAsync(IServiceProvider services, (FollowedReader Session, Task Ends) reader, bool snapshots)
    {
        if (snapshots)
        {
            await reader.Ends.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            return;
        }
        using var scope = services.CreateScope();
        var observer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        // Each statement can use another pooled connection, so ask for the latest one every time.
        while (await observer.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE session_id={reader.Session.Id} AND blocking_session_id>0").SingleAsync(timeout.Token) == 0)
        {
            Assert.False(reader.Ends.IsCompleted, "The reader ended before it met the writer.");
            await Task.Delay(25, timeout.Token);
        }
    }

    /// <summary>
    /// Tells the database session of the read under test from the sweep's, which reads the same rows every second:
    /// the read runs in this test's own flow or in an HTTP request.
    /// </summary>
    private sealed class FollowedReader : DbCommandInterceptor
    {
        private readonly AsyncLocal<bool> _inThisFlow = new();
        private volatile int _id;
        private volatile bool _following;

        internal int Id => _id;

        internal void Follow()
        {
            _inThisFlow.Value = true;
            _following = true;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_following && (_inThisFlow.Value || new HttpContextAccessor().HttpContext is not null))
            {
                _id = ((SqlConnection)command.Connection!).ServerProcessId;
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Sets the test database's READ_COMMITTED_SNAPSHOT, and turns it off again, as the fixture has it.</summary>
    private sealed class SnapshotSetting(EndatixIntegrationWebHostFixture fixture, bool on) : IAsyncDisposable
    {
        internal static async Task<SnapshotSetting> SetAsync(EndatixIntegrationWebHostFixture fixture, bool on)
        {
            if (on)
            {
                await AlterAsync(fixture, on: true);
            }
            return new(fixture, on);
        }

        public async ValueTask DisposeAsync()
        {
            if (on)
            {
                await AlterAsync(fixture, on: false);
            }
        }

        private static async Task AlterAsync(EndatixIntegrationWebHostFixture fixture, bool on)
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlRawAsync(on
                ? "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE"
                : "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE", CancellationToken.None);
            // The change closed every other connection, the pooled ones included.
            SqlConnection.ClearAllPools();
        }
    }
}
