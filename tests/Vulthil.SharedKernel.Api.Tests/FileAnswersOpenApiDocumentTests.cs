using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins how a generated OpenAPI document describes an endpoint that answers with a file.
/// </summary>
public sealed class FileAnswersOpenApiDocumentTests : BaseUnitTestCase
{
    private static readonly Dictionary<string, Delegate> _handlers = new(StringComparer.Ordinal)
    {
        ["bytes"] = static () => TypedResults.File(new byte[] { 1 }, "application/pdf"),
        ["stream"] = static () => TypedResults.File(new MemoryStream(), "application/pdf"),
        ["callback"] = static () => TypedResults.Stream(static _ => Task.CompletedTask, "application/pdf"),
        ["physical file"] = static () => TypedResults.PhysicalFile("photo.png"),
        ["virtual file"] = static () => TypedResults.VirtualFile("photo.png"),
        ["task"] = static () => Task.FromResult(TypedResults.File(new byte[] { 1 })),
        ["value task"] = static () => ValueTask.FromResult(TypedResults.File(new byte[] { 1 })),
        ["choice"] = static Results<FileContentHttpResult, NotFound> () => TypedResults.NotFound(),
        ["task of a choice"] = static Task<Results<NotFound, FileStreamHttpResult>> () => Task.FromResult<Results<NotFound, FileStreamHttpResult>>(TypedResults.NotFound()),
    };

    public static TheoryData<string> Handlers => [.. _handlers.Keys];

    [Theory]
    [MemberData(nameof(Handlers))]
    public async Task AFileIsBinaryContentOfAnyMediaType(string handler)
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", _handlers[handler]));

        // Assert
        var content = responses["200"]!["content"]!.AsObject().ShouldHaveSingleItem();
        content.Key.ShouldBe("*/*");
        ((string?)content.Value!["schema"]!["type"]).ShouldBe("string");
        ((string?)content.Value["schema"]!["format"]).ShouldBe("binary");
        ((string?)responses["200"]!["description"]).ShouldBe("OK");
    }

    [Fact]
    public async Task AFileOfAControllerIsBinaryContentToo()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(static _ => { });

        // Assert
        ((string?)responses["200"]!["content"]!["*/*"]!["schema"]!["format"]).ShouldBe("binary");
    }

    [Fact]
    public async Task AFileNextToAnotherAnswerKeepsThatAnswer()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", static Results<FileContentHttpResult, Ok<int>> () => TypedResults.Ok(1)));

        // Assert
        responses["200"]!["content"]!.AsObject().Select(static content => content.Key).ShouldBe(["application/json", "*/*"], ignoreOrder: true);
    }

    [Fact]
    public async Task AFileThatTheEndpointDescribesItselfStaysAsItIs()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host
            .MapGet("/photo", static () => TypedResults.File(new byte[] { 1 }, "image/png"))
            .Produces<Stream>(StatusCodes.Status200OK, "image/png"));

        // Assert
        responses["200"]!["content"]!.AsObject().ShouldHaveSingleItem().Key.ShouldBe("image/png");
    }

    [Fact]
    public async Task AnAnswerWithoutAFileHasNoContent()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", static () => TypedResults.Ok()));

        // Assert
        responses["200"]!.AsObject().ContainsKey("content").ShouldBeFalse();
    }

    private static async Task<JsonNode> ReadResponsesAsync(Action<WebApplication> mapEndpoint)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();
        builder.Services.AddControllers().AddApplicationPart(typeof(FileAnswersOpenApiDocumentTests).Assembly);

        await using var app = builder.Build();
        mapEndpoint(app);
        app.MapControllers();
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);
        var paths = JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!["paths"]!;

        return (paths["/photo"] ?? paths["/controller-photo"])!["get"]!["responses"]!;
    }
}

[ApiController]
public sealed class FileAnswersController : ControllerBase
{
    [HttpGet("/controller-photo")]
    public Task<FileContentResult> Get() => Task.FromResult(File([1], "image/png"));
}
