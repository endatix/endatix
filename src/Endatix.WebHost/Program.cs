using Endatix.Hosting;

// In a container this process is PID 1, which ignores the abort an unhandled exception ends with: it would spin
// instead of exiting, and no restart policy would apply. An ordinary exit with a non-zero code ends it. This holds for
// every unhandled exception, at startup or later, so the runtime writes no crash dump for one.
AppDomain.CurrentDomain.UnhandledException += (_, unhandled) =>
{
    Console.Error.WriteLine($"Unhandled exception. {unhandled.ExceptionObject}");
    Environment.Exit(1);
};

var builder = WebApplication.CreateBuilder(args);

builder.Host.ConfigureEndatix();

var app = builder.Build();

app.UseEndatix();

await app.RunAsync();
