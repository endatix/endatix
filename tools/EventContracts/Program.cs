using Endatix.EventContracts;

var (schemas, records) = args switch
{
    [] => ("contracts/events", "src/Endatix.Messaging/Events"),
    [var schemaFolder, var recordFolder] => (schemaFolder, recordFolder),
    _ => throw new ArgumentException("Pass a schema folder and a record folder, or nothing.")
};
await EventRecordGenerator.WriteAsync(schemas, records, CancellationToken.None);
