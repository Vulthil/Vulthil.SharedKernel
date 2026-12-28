using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins which hosted services start. The builds of the samples cover the run in the real document tool: they write their
/// OpenAPI documents without a broker and a database.
/// </summary>
public sealed class DocumentBuildHostedServicesTests : BaseUnitTestCase
{
    [Fact]
    public async Task InADocumentBuildOnlyTheWebServerStarts()
    {
        // Arrange
        var background = new BackgroundWork();
        await using var app = CreateApp(services =>
        {
            services.AddHostedService(_ => background);
            DocumentBuildHostedServices.StartOnlyTheWebServer(services);
            services.AddSingleton<IHostedService>(background);
        });

        // Act
        await app.StartAsync(CancellationToken);

        // Assert
        background.Starts.ShouldBe(0);
        var document = await ReadDocumentAsync(app);
        document["paths"]!.AsObject().ContainsKey("/orders").ShouldBeTrue();
    }

    [Fact]
    public async Task InANormalRunEveryHostedServiceStarts()
    {
        // Arrange
        var background = new BackgroundWork();
        await using var app = CreateApp(services => services.AddSingleton<IHostedService>(background));

        // Act
        await app.StartAsync(CancellationToken);

        // Assert
        background.Starts.ShouldBe(1);
    }

    private static WebApplication CreateApp(Action<IServiceCollection> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();
        configure(builder.Services);

        var app = builder.Build();
        app.MapGet("/orders", static () => 1);
        app.MapOpenApiEndpoints();

        return app;
    }

    private static async Task<JsonNode> ReadDocumentAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!;
    }

    private sealed class BackgroundWork : IHostedService
    {
        public int Starts { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
