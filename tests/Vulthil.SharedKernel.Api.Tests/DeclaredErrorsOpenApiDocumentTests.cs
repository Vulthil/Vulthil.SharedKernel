using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Generates a real OpenAPI document from an in-memory host to pin the documentation contract of the typed-result
/// extensions: an operation documents its success status, a <c>500</c>, and exactly the error types it declares —
/// nothing else — whether the declaration comes from <c>ProducesErrors</c> or from <see cref="ProducesErrorAttribute"/>.
/// </summary>
public sealed class DeclaredErrorsOpenApiDocumentTests : BaseUnitTestCase
{
    [Fact]
    public async Task DeclaredErrorsAreDocumentedAndUndeclaredOnesAreNot()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
        {
            host.MapGet("/declared", () => Result.Success(1).ToIResult())
                .ProducesErrors(ErrorType.NotFound, ErrorType.Validation);
            host.MapGet("/bare", () => Result.Success(1).ToIResult());
        });

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ResponseCodes(document, "/declared", "get").ShouldBe(["200", "400", "404", "500"]);
        ResponseCodes(document, "/bare", "get").ShouldBe(["200", "500"]);
    }

    [Fact]
    public async Task AnAttributeOnTheHandlerDocumentsTheDeclaredError()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
            host.MapDelete("/attributed", [ProducesError(ErrorType.Conflict)] () => Result.Success().ToIResult()));

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ResponseCodes(document, "/attributed", "delete").ShouldBe(["204", "409", "500"]);
    }

    [Fact]
    public async Task DeclaredErrorsAreDocumentedAsProblemJson()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
            host.MapGet("/declared", () => Result.Success(1).ToIResult()).ProducesErrors(ErrorType.NotFound));

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        var notFound = document.RootElement
            .GetProperty("paths").GetProperty("/declared").GetProperty("get").GetProperty("responses").GetProperty("404");
        notFound.GetProperty("content").TryGetProperty("application/problem+json", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task TheValidationProblemSchemaDocumentsTheErrorCodesLikeTheErrors()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
            host.MapGet("/declared", () => Result.Success(1).ToIResult()).ProducesErrors(ErrorType.Validation));

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        var properties = document.RootElement
            .GetProperty("components").GetProperty("schemas").GetProperty("HttpValidationProblemDetails").GetProperty("properties");
        properties.GetProperty("errorCodes").GetRawText().ShouldBe(properties.GetProperty("errors").GetRawText());
    }

    [Fact]
    public async Task TheProblemSchemaDocumentsBothErrorMapsLikeTheValidationProblem()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
            host.MapGet("/declared", () => Result.Success(1).ToIResult()).ProducesErrors(ErrorType.Validation, ErrorType.NotFound));

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var validationErrors = schemas.GetProperty("HttpValidationProblemDetails").GetProperty("properties").GetProperty("errors").GetRawText();
        var properties = schemas.GetProperty("ProblemDetails").GetProperty("properties");
        properties.GetProperty("errors").GetRawText().ShouldBe(validationErrors);
        properties.GetProperty("errorCodes").GetRawText().ShouldBe(validationErrors);
    }

    [Fact]
    public async Task TheServerErrorOfEachOperationRefersToTheProblemSchemaWithBothErrorMaps()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
        {
            host.MapGet("/bare", () => Result.Success(1).ToIResult());
            host.MapGet("/declared", () => Result.Success(1).ToIResult()).ProducesErrors(ErrorType.NotFound);
        });

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ProblemSchema(document, "/bare", "500").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/ProblemDetails");
        ProblemSchema(document, "/declared", "500").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/ProblemDetails");
        ProblemSchema(document, "/declared", "404").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/ProblemDetails");
        var properties = document.RootElement
            .GetProperty("components").GetProperty("schemas").GetProperty("ProblemDetails").GetProperty("properties");
        properties.TryGetProperty("errors", out _).ShouldBeTrue();
        properties.TryGetProperty("errorCodes", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task TheServerErrorSchemaUsesTheNameThatTheCallerGives()
    {
        // Arrange
        await using var app = await StartHostAsync(
            host => host.MapGet("/bare", () => Result.Success(1).ToIResult()),
            options => options.CreateSchemaReferenceId = static typeInfo => $"My{OpenApiOptions.CreateDefaultSchemaReferenceId(typeInfo)}");

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ProblemSchema(document, "/bare", "500").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/MyProblemDetails");
    }

    [Fact]
    public async Task TheServerErrorSchemaIsInlineWhenTheCallerGivesNoName()
    {
        // Arrange
        await using var app = await StartHostAsync(
            host => host.MapGet("/bare", () => Result.Success(1).ToIResult()),
            options => options.CreateSchemaReferenceId = static _ => null);

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ProblemSchema(document, "/bare", "500").GetProperty("properties").TryGetProperty("errorCodes", out _).ShouldBeTrue();
    }

    private static async Task<WebApplication> StartHostAsync(Action<WebApplication> mapEndpoints, Action<OpenApiOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, configure ?? (static _ => { }));

        var app = builder.Build();
        mapEndpoints(app);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        return app;
    }

    private static async Task<JsonDocument> ReadDocumentAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);
        var json = await client.GetStringAsync(documentUri, CancellationToken);

        return JsonDocument.Parse(json);
    }

    private static JsonElement ProblemSchema(JsonDocument document, string path, string status) =>
        document.RootElement
            .GetProperty("paths").GetProperty(path).GetProperty("get").GetProperty("responses").GetProperty(status)
            .GetProperty("content").GetProperty("application/problem+json").GetProperty("schema");

    private static string[] ResponseCodes(JsonDocument document, string path, string verb) =>
        [.. document.RootElement
            .GetProperty("paths").GetProperty(path).GetProperty(verb).GetProperty("responses")
            .EnumerateObject()
            .Select(response => response.Name)
            .Order()];
}
