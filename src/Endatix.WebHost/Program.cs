using Endatix.Hosting;
using Endatix.WebHost;

var maintenance = args.Contains("--complete-webhook-cutover", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(a => a != "--complete-webhook-cutover").ToArray());

builder.Host.ConfigureEndatix();

var app = builder.Build();

if (maintenance)
{
    await WebHookMaintenance.RunAsync(app);
    return;
}

app.UseEndatix();

await app.RunAsync();
