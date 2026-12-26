using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.SharedKernel.Exceptions;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins what a client gets for an error record with a <see cref="PublicErrorAttribute"/>: the <c>errorData</c> member of
/// the problem response, and its description in the OpenAPI document.
/// </summary>
public sealed class PublicErrorTests : BaseUnitTestCase
{
    private WebApplication? _app;
    private HttpClient? _client;

    private HttpClient Client => _client ?? throw new InvalidOperationException("The test server is not started.");

    protected override async ValueTask InitializeAsyncCore()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetailsHandling();
        builder.Services.AddOpenApiServices();
        builder.Services.AddControllers().AddApplicationPart(typeof(PublicErrorTests).Assembly);

        _app = builder.Build();
        _app.UseProblemDetailsHandling();
        _app.MapControllers();
        _app.MapGet("/parcels/{state}", (string state) => Find(state).ToIResult());
        _app.MapGet("/letters", () => new Outcome<int, Letters.LetterError>(new Letters.Lost(3)).ToIResult());
        _app.MapGet("/result", () => Result.Failure<int>(new Parcels.Lost("P-1", 2)).ToIResult());
        _app.MapGet("/throws", IResult () => throw new ParcelLostException());
        _app.MapOpenApiEndpoints();

        await _app.StartAsync(CancellationToken);
        _client = _app.GetTestClient();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("/parcels/lost")]
    [InlineData("/result")]
    [InlineData("/throws")]
    [InlineData("/public-error-controller/typed")]
    [InlineData("/public-error-controller/action")]
    public async Task APublicErrorIsAnsweredWithItsNameAndItsOwnProperties(string path)
    {
        // Act
        var problem = await GetJsonAsync(path);

        // Assert
        problem["errorData"].ShouldNotBeNull().ToJsonString().ShouldBe("""{"$type":"Lost","parcelId":"P-1","days_missing":2}""");
    }

    [Fact]
    public async Task ThePropertiesThatEveryErrorHasStayInTheOtherMembers()
    {
        // Act
        var problem = await GetJsonAsync("/parcels/lost");

        // Assert
        ((string?)problem["detail"]).ShouldBe("Parcel P-1 is lost.");
        ((string?)problem["errorCodes"]?[""]?[0]).ShouldBe("Parcel.Lost");
        ((string?)problem["errors"]?[""]?[0]).ShouldBe("Parcel P-1 is lost.");
    }

    [Fact]
    public async Task AnErrorWithoutTheAttributeKeepsItsPropertiesPrivate()
    {
        // Act
        var problem = await GetJsonAsync("/parcels/blocked");

        // Assert
        problem.ContainsKey("errorData").ShouldBeFalse();
        problem.ToJsonString().ShouldNotContain("internal-7");
    }

    [Fact]
    public async Task APublicErrorWithAValidationTypeHasItsDataInTheValidationProblem()
    {
        // Act
        var problem = await GetJsonAsync("/parcels/heavy");

        // Assert
        problem["errorData"].ShouldNotBeNull().ToJsonString().ShouldBe("""{"$type":"TooHeavy","maximum":{"kilograms":20}}""");
    }

    [Theory]
    [InlineData("/parcels/{state}")]
    [InlineData("/public-error-controller/typed")]
    public async Task EachProblemResponseDocumentsThePublicErrorsOfItsStatus(string path)
    {
        // Act
        var document = await GetJsonAsync("/openapi/v1.json");

        // Assert
        ErrorDataOf(document, path, "404").ShouldBe(["#/components/schemas/LostData"]);
        ErrorDataOf(document, path, "400").ShouldBe(["#/components/schemas/TooHeavyData"]);
        ErrorDataOf(document, path, "409").ShouldBe(["#/components/schemas/AlreadyReturnedData", "#/components/schemas/InTransitData"], ignoreOrder: true);
        ErrorDataOf(document, path, "403").ShouldBeEmpty();
    }

    [Fact]
    public async Task TheProblemResponseOfAPublicErrorKeepsItsProblemSchema()
    {
        // Act
        var document = await GetJsonAsync("/openapi/v1.json");

        // Assert
        ((string?)ProblemSchema(document, "/parcels/{state}", "404")["allOf"]?[0]?["$ref"]).ShouldBe("#/components/schemas/ProblemDetails");
        ((string?)ProblemSchema(document, "/parcels/{state}", "400")["allOf"]?[0]?["$ref"]).ShouldBe("#/components/schemas/HttpValidationProblemDetails");
    }

    [Fact]
    public async Task ThePublicErrorSchemaHasTheNameAndTheOwnPropertiesOfTheRecord()
    {
        // Act
        var document = await GetJsonAsync("/openapi/v1.json");

        // Assert
        var schemas = document["components"]?["schemas"]?["LostData"]?["allOf"].ShouldNotBeNull();
        ((string?)schemas![0]?["$ref"]).ShouldBe("#/components/schemas/ErrorData");
        var schema = schemas[1]!;
        var properties = schema["properties"]!.AsObject();
        properties.Select(static property => property.Key).ShouldBe(["$type", "parcelId", "days_missing"]);
        ((string?)properties["$type"]?["enum"]?[0]).ShouldBe("Lost");
        ((string?)properties["parcelId"]?["type"]).ShouldBe("string");
        schema["required"]!.AsArray().Select(static name => (string?)name).ShouldBe(["$type", "parcelId", "days_missing"], ignoreOrder: true);
    }

    [Fact]
    public async Task ErrorsThatShareAStatusCodeAreDeclaredWithTheBaseThatMapsEachNameToItsSchema()
    {
        // Act
        var document = await GetJsonAsync("/openapi/v1.json");

        // Assert
        ((string?)DeclaredErrorData(document, "/parcels/{state}", "409")?["$ref"]).ShouldBe("#/components/schemas/ErrorData");
        var discriminator = document["components"]?["schemas"]?["ErrorData"]?["discriminator"].ShouldNotBeNull();
        ((string?)discriminator!["propertyName"]).ShouldBe("$type");
        ((string?)discriminator["mapping"]?["InTransit"]).ShouldBe("#/components/schemas/InTransitData");
        ((string?)discriminator["mapping"]?["AlreadyReturned"]).ShouldBe("#/components/schemas/AlreadyReturnedData");
    }

    [Fact]
    public async Task TwoRecordsWithTheSameNameOnTwoEndpointsGetTheirOwnSchemas()
    {
        // Act
        var document = await GetJsonAsync("/openapi/v1.json");

        // Assert
        ErrorDataOf(document, "/parcels/{state}", "404").ShouldBe(["#/components/schemas/LostData"]);
        ErrorDataOf(document, "/letters", "404").ShouldBe(["#/components/schemas/LostData2", "#/components/schemas/UnreadableData"], ignoreOrder: true);
        document["components"]?["schemas"]?["LostData2"]?["properties"]?["copies"].ShouldNotBeNull();
    }

    [Fact]
    public async Task ARecordWhoseNameIsTakenIsFoundByTheDiscriminatorOfItsOwnResponse()
    {
        // Act
        var document = await GetJsonAsync("/openapi/v1.json");

        // Assert
        ((string?)document["components"]?["schemas"]?["ErrorData"]?["discriminator"]?["mapping"]?["Lost"]).ShouldBe("#/components/schemas/LostData");
        ((string?)DeclaredErrorData(document, "/letters", "404")?["discriminator"]?["mapping"]?["Lost"]).ShouldBe("#/components/schemas/LostData2");
    }

    [Fact]
    public void TwoPublicErrorsWithTheSameNameInOneErrorTypeAreReported()
    {
        // Act
        var exception = Should.Throw<InvalidOperationException>(() => ErrorRecords.PublicOf(typeof(AmbiguousError)));

        // Assert
        exception.Message.ShouldContain(typeof(Ambiguous.First.Same).ToString());
        exception.Message.ShouldContain(typeof(Ambiguous.Second.Same).ToString());
    }

    internal static Outcome<int, ParcelError> Find(string state) => state switch
    {
        "lost" => new Outcome<int, ParcelError>(new Parcels.Lost("P-1", 2)),
        "blocked" => new Outcome<int, ParcelError>(new Blocked("internal-7")),
        "heavy" => new Outcome<int, ParcelError>(new TooHeavy(new Weight(20))),
        _ => new Outcome<int, ParcelError>(1),
    };

    private async Task<JsonObject> GetJsonAsync(string path)
    {
        using var response = await Client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

        return JsonNode.Parse(await response.Content.ReadAsStringAsync(CancellationToken))!.AsObject();
    }

    private static JsonNode ProblemSchema(JsonObject document, string path, string status) =>
        document["paths"]?[path]?["get"]?["responses"]?[status]?["content"]?["application/problem+json"]?["schema"]
            ?? throw new JsonException($"The document has no problem response {status} for {path}.");

    private static JsonNode? DeclaredErrorData(JsonObject document, string path, string status) =>
        ProblemSchema(document, path, status)["allOf"]?[1]?["properties"]?["errorData"];

    private static string[] ErrorDataOf(JsonObject document, string path, string status)
    {
        var schemas = DeclaredErrorData(document, path, status)?["oneOf"]?.AsArray()
            ?? ProblemSchema(document, path, status)["allOf"]?[2]?["oneOf"]?.AsArray()
            ?? [];

        return [.. schemas.Select(static schema => (string)(schema!["$ref"] ?? schema["properties"]!["errorData"]!["$ref"])!)];
    }

    public sealed record Weight(int Kilograms);

    public abstract record ParcelError(string Code, string Description) : Error(Code, Description);

    public static class Parcels
    {
        [PublicError]
        [ErrorType(ErrorType.NotFound)]
        public sealed record Lost(string ParcelId, [property: JsonPropertyName("days_missing")] int DaysMissing)
            : ParcelError("Parcel.Lost", $"Parcel {ParcelId} is lost.");
    }

    [PublicError]
    [ErrorType(ErrorType.Validation)]
    public sealed record TooHeavy(Weight Maximum) : ParcelError("Parcel.TooHeavy", "The parcel is too heavy.");

    [ErrorType(ErrorType.Forbidden)]
    public sealed record Blocked(string CustomsFile) : ParcelError("Parcel.Blocked", "Customs blocked the parcel.");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public abstract record MovementError(string Code, string Description) : ParcelError(Code, Description);

    public sealed record InTransit() : MovementError("Parcel.InTransit", "The parcel is on its way.");

    public sealed record AlreadyReturned(DateOnly ReturnedOn) : MovementError("Parcel.Returned", "The parcel went back.");

    public sealed class ParcelLostException() : DomainException(new Parcels.Lost("P-1", 2));

    public static class Letters
    {
        public abstract record LetterError(string Code, string Description) : Error(Code, Description);

        [PublicError]
        [ErrorType(ErrorType.NotFound)]
        public sealed record Lost(int Copies) : LetterError("Letter.Lost", "The letter is lost.");

        [PublicError]
        [ErrorType(ErrorType.NotFound)]
        public sealed record Unreadable() : LetterError("Letter.Unreadable", "Nobody can read the address.");
    }

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public abstract record AmbiguousError(string Code, string Description) : Error(Code, Description);

    public static class Ambiguous
    {
        public static class First
        {
            public sealed record Same() : AmbiguousError("First", "First");
        }

        public static class Second
        {
            public sealed record Same() : AmbiguousError("Second", "Second");
        }
    }
}

[ApiController]
[Route("public-error-controller")]
public sealed class PublicErrorController : ControllerBase
{
    [HttpGet("typed")]
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "MVC does not route to static methods.")]
    public Results<Ok<int>, ProblemHttpResult<PublicErrorTests.ParcelError>> Typed() => PublicErrorTests.Find("lost").ToIResult();

    [HttpGet("action")]
    public IActionResult Action() => PublicErrorTests.Find("lost").ToActionResult(this);
}
