using Endatix.Hosting;

// As PID 1 in a container the process ignores the abort an unhandled exception ends with and would hang.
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
