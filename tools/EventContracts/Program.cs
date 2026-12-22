using Endatix.EventContracts;

await EventRecordGenerator.WriteAsync("contracts/events", "src/Endatix.Messaging/Events", CancellationToken.None);
