using Endatix.Core.Entities;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class OutboxMessageViewTests
{
    [Fact]
    public void MessageBody_RowWithBody_IsTheRowsBody()
    {
        // Arrange
        var row = new OutboxMessage("submission.updated", "{}", tenantId: 5, DateTime.UtcNow, schemaVersion: 1)
        {
            MessageBody = """{"formId":"12","submissionId":"34","changes":["answers"]}""",
        };

        // Act
        IOutboxMessage view = new OutboxMessageView(row);

        // Assert
        view.MessageBody.Should().Be(row.MessageBody);
    }
}
