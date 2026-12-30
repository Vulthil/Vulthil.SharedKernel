using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins that options which are not valid stop a normal run, and not a build that reads the OpenAPI document.
/// </summary>
public sealed class DocumentBuildStartupValidatorTests : BaseUnitTestCase
{
    [Fact]
    public async Task InADocumentBuildOptionsThatAreNotValidDoNotStopTheHost()
    {
        // Arrange
        await using var app = CreateApp(services =>
        {
            AddInvalidOptions<SettingsBefore>(services);
            DocumentBuildStartupValidator.Register(services);
            AddInvalidOptions<SettingsAfter>(services);
        });

        // Act
        await app.StartAsync(CancellationToken);

        // Assert
        using var client = app.GetTestClient();
        (await client.GetStringAsync(new Uri("/orders", UriKind.Relative), CancellationToken)).ShouldBe("1");
    }

    [Fact]
    public async Task InANormalRunOptionsThatAreNotValidStopTheHost()
    {
        // Arrange
        await using var app = CreateApp(AddInvalidOptions<SettingsBefore>);

        // Act
        var start = () => app.StartAsync(CancellationToken);

        // Assert
        await start.ShouldThrowAsync<OptionsValidationException>();
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task InADocumentBuildAnAsynchronousValidatorDoesNotRun()
    {
        // Arrange
        await using var app = CreateApp(services =>
        {
            services.AddSingleton<IAsyncStartupValidator, FailingValidator>();
            DocumentBuildStartupValidator.Register(services);
            services.AddSingleton<IAsyncStartupValidator, FailingValidator>();
        });

        // Act
        var start = () => app.StartAsync(CancellationToken);

        // Assert
        await start.ShouldNotThrowAsync();
    }

    private sealed class FailingValidator : IAsyncStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken = default) =>
            throw new OptionsValidationException("Settings", typeof(SettingsBefore), ["The name is missing."]);
    }
#endif

    private static void AddInvalidOptions<TOptions>(IServiceCollection services)
        where TOptions : class =>
        services.AddOptions<TOptions>().ValidateDataAnnotations().ValidateOnStart();

    private static WebApplication CreateApp(Action<IServiceCollection> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();
        configure(builder.Services);

        var app = builder.Build();
        app.MapGet("/orders", static () => 1);

        return app;
    }

    private sealed class SettingsBefore
    {
        [Required]
        public string? Name { get; set; }
    }

    private sealed class SettingsAfter
    {
        [Required]
        public string? Name { get; set; }
    }
}
