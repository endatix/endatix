using Endatix.EventContracts;

const string schemas = "contracts/events";
const string records = "src/Endatix.Messaging/Events";

if (!Directory.Exists(schemas) || !Directory.Exists(records))
{
    await Console.Error.WriteLineAsync("Run this from the repository root: dotnet run --project tools/EventContracts");
    return 1;
}

var generated = await EventRecordGenerator.GenerateAsync(schemas, CancellationToken.None);
foreach (var stale in Directory.EnumerateFiles(records, "*.g.cs").Where(path => !generated.ContainsKey(Path.GetFileName(path))))
{
    File.Delete(stale);
}
foreach (var (file, source) in generated)
{
    await File.WriteAllTextAsync(Path.Combine(records, file), source);
    Console.WriteLine($"Wrote {records}/{file}");
}
return 0;
