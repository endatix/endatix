using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData("/draft")]
    [InlineData("/draft/diff?against=published")]
    public async Task A_busy_lookup_on_a_locked_live_form_is_bounded_and_names_its_error_code(string route)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        using var scope = fixture.Factory.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using (var transaction = await holder.Database.BeginTransactionAsync(Cancellation))
        {
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM Forms WITH (XLOCK, ROWLOCK, INDEX(PK_Forms)) WHERE Id={FormId(form)}", Cancellation);
            var started = Stopwatch.GetTimestamp();

            using var refused = await editor.GetAsync(form + route, Cancellation);

            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            Assert.Equal("draft_busy", problem.GetProperty("errorCode").GetString());
            Assert.Equal("1", refused.Headers.RetryAfter!.ToString());
            await transaction.RollbackAsync(Cancellation);
        }
        using var read = await editor.GetAsync(form + route, Cancellation);
        read.EnsureSuccessStatusCode();
    }
}
