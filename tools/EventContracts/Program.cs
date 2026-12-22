using Endatix.EventContracts;

var (schemas, records) = args is [var schemaFolder, var recordFolder]
    ? (schemaFolder, recordFolder)
    : ("contracts/events", "src/Endatix.Messaging/Events");
await EventRecordGenerator.WriteAsync(schemas, records, CancellationToken.None);
