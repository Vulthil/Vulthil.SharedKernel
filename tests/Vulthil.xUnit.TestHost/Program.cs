// Minimal application with minimal hosting, so the tests of Vulthil.xUnit can run a host that an entry point builds,
// starts and disposes on a thread of its own.
using Vulthil.xUnit.TestHost;

var ignoresArguments = args.Contains($"--{TestHostSettings.IgnoresArguments}={bool.TrueString}");
var builder = ignoresArguments ? WebApplication.CreateBuilder() : WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("secrets.json", optional: true);
builder.Configuration[TestHostSettings.WrittenByTheApplication] = bool.TrueString;
builder.Services.AddSingleton(new EarlySettings(builder.Configuration[TestHostSettings.Probe]));
var catchesFailures = builder.Configuration.GetValue<bool>(TestHostSettings.CatchesFailures);

try
{
    await using var app = builder.Build();
    app.Services.GetService<StartupStep>()?.Run();
    await app.RunAsync();
}
catch (Exception) when (catchesFailures)
{
    // Many applications only log a failure here, so for the test the entry point then ends without one.
}

/// <summary>
/// Public entry-point marker so test factories can close <c>WebApplicationFactory&lt;TEntryPoint&gt;</c> over this host.
/// </summary>
public partial class Program
{
    protected Program()
    {
    }
}
