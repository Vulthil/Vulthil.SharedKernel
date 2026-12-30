using System.Globalization;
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

    public static TheoryData<Type> FileTypes =>
    [
        typeof(FileContentHttpResult),
        typeof(FileStreamHttpResult),
        typeof(PhysicalFileHttpResult),
        typeof(VirtualFileHttpResult),
        typeof(PushStreamHttpResult),
        typeof(FileContentResult),
        typeof(FileStreamResult),
        typeof(FileResult),
    ];

    [Theory]
    [MemberData(nameof(Handlers))]
    public async Task AFileIsBinaryContentOfAnyMediaType(string handler)
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", _handlers[handler]));

        // Assert
        MediaTypeOfFile(responses["200"]!).ShouldBe("*/*");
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

    [Theory]
    [MemberData(nameof(FileTypes))]
    public async Task AFileTypeThatTheEndpointNamesIsBinaryContentOfAnyMediaType(Type fileType)
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", static IResult () => TypedResults.Empty).Produces(StatusCodes.Status200OK, fileType));

        // Assert
        MediaTypeOfFile(responses["200"]!).ShouldBe("*/*");
    }

    [Theory]
    [MemberData(nameof(FileTypes))]
    public async Task AFileTypeThatTheEndpointNamesAddsNoSchemaToTheDocument(Type fileType)
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host => host.MapGet("/photo", static IResult () => TypedResults.Empty).Produces(StatusCodes.Status200OK, fileType));

        // Assert
        var schemas = document["components"]!["schemas"]!.AsObject().Select(static schema => schema.Key).ToArray();
        schemas.ShouldNotContain(fileType.Name);
        schemas.ShouldNotContain("EntityTagHeaderValue");
        schemas.ShouldNotContain("StringSegment");
        schemas.ShouldNotContain("ReadOnlyMemoryOfbyte");
    }

    [Theory]
    [InlineData(StatusCodes.Status206PartialContent)]
    [InlineData(StatusCodes.Status400BadRequest)]
    public async Task AFileTypeOfAnotherStatusCodeIsBinaryContentToo(int statusCode)
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", static () => TypedResults.Ok(1)).Produces<FileContentHttpResult>(statusCode));

        // Assert
        MediaTypeOfFile(responses[statusCode.ToString(CultureInfo.InvariantCulture)]!).ShouldBe("*/*");
        responses["200"]!["content"]!.AsObject().ShouldHaveSingleItem().Key.ShouldBe("application/json");
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("application/geo+json")]
    public async Task AFileTypeWithAMediaTypeKeepsThatMediaType(string mediaType)
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host
            .MapGet("/photo", static IResult () => TypedResults.Empty)
            .Produces<FileContentHttpResult>(StatusCodes.Status200OK, mediaType));

        // Assert
        MediaTypeOfFile(responses["200"]!).ShouldBe(mediaType);
    }

    [Fact]
    public async Task AFileThatTheEndpointReturnsAndNamesIsDescribedOnce()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host
            .MapGet("/photo", static () => TypedResults.File(new byte[] { 1 }))
            .Produces<FileContentHttpResult>());

        // Assert
        MediaTypeOfFile(responses["200"]!).ShouldBe("*/*");
    }

    [Fact]
    public async Task AFileThatCanBeNullIsDescribedOnce()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host
            .MapGet("/photo", static FileContentHttpResult? () => null)
            .Produces<FileContentHttpResult>());

        // Assert
        MediaTypeOfFile(responses["200"]!).ShouldBe("*/*");
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task AFileTypeNextToAnotherAnswerKeepsThatAnswer()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host
            .MapGet("/photo", static () => TypedResults.Ok(1))
            .Produces<FileContentHttpResult>()
            .Produces<Guid>());

        // Assert
        var content = responses["200"]!["content"]!;
        content.AsObject().Select(static mediaType => mediaType.Key).ShouldBe(["application/json", "*/*"], ignoreOrder: true);
        content["application/json"]!["schema"]!["anyOf"]!.AsArray().Select(static answer => (string?)answer!["format"]).ShouldBe(["int32", "uuid"], ignoreOrder: true);
        ((string?)content["*/*"]!["schema"]!["format"]).ShouldBe("binary");
    }
#endif

    [Fact]
    public async Task AStreamThatTheEndpointNamesStaysAsItIs()
    {
        // Arrange & Act
        var responses = await ReadResponsesAsync(host => host.MapGet("/photo", static IResult () => TypedResults.Empty).Produces<Stream>());

        // Assert
        var content = responses["200"]!["content"]!.AsObject().ShouldHaveSingleItem();
        content.Key.ShouldBe("application/json");
        ((string?)content.Value!["schema"]!["$ref"]).ShouldBe("#/components/schemas/Stream");
    }

    [Theory]
    [InlineData("/named-photo", "*/*")]
    [InlineData("/json/returned-photo", "*/*")]
    [InlineData("/json/named-photo", "*/*")]
    [InlineData("/json/pdf", "application/pdf")]
    public async Task AFileOfAControllerHasNoMediaTypeOfASerializer(string path, string mediaType)
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(static _ => { });

        // Assert
        MediaTypeOfFile(document["paths"]![path]!["get"]!["responses"]!["200"]!).ShouldBe(mediaType);
    }

    private static string MediaTypeOfFile(JsonNode response)
    {
        var content = response["content"]!.AsObject().ShouldHaveSingleItem();
        var schema = content.Value!["schema"]!.AsObject();
        schema.Count.ShouldBe(2);
        ((string?)schema["type"]).ShouldBe("string");
        ((string?)schema["format"]).ShouldBe("binary");

        return content.Key;
    }

    private static async Task<JsonNode> ReadResponsesAsync(Action<WebApplication> mapEndpoint)
    {
        var paths = (await ReadDocumentAsync(mapEndpoint))["paths"]!;

        return (paths["/photo"] ?? paths["/controller-photo"])!["get"]!["responses"]!;
    }

    private static async Task<JsonNode> ReadDocumentAsync(Action<WebApplication> mapEndpoint)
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

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!;
    }
}

[ApiController]
public sealed class FileAnswersController : ControllerBase
{
    [HttpGet("/controller-photo")]
    public Task<FileContentResult> Get() => Task.FromResult(File([1], "image/png"));

    [HttpGet("/named-photo")]
    [ProducesResponseType<FileContentResult>(StatusCodes.Status200OK)]
    public IActionResult GetNamed() => File([1], "image/png");
}

[ApiController]
[Produces("application/json")]
public sealed class JsonFileAnswersController : ControllerBase
{
    [HttpGet("/json/returned-photo")]
    public FileContentResult Get() => File([1], "image/png");

    [HttpGet("/json/named-photo")]
    [ProducesResponseType<FileContentResult>(StatusCodes.Status200OK)]
    public IActionResult GetNamed() => File([1], "image/png");

    [HttpGet("/json/pdf")]
    [ProducesResponseType<FileContentResult>(StatusCodes.Status200OK, "application/pdf")]
    public IActionResult GetPdf() => File([1], "application/pdf");
}
