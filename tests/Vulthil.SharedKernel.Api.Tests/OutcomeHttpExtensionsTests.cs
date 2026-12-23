using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Sends real requests to a test server and reads its OpenAPI document, so the status codes that an outcome answers
/// with and the ones it documents are pinned together, on a minimal API endpoint and on a controller.
/// </summary>
public sealed class OutcomeHttpExtensionsTests : BaseUnitTestCase
{
    [Theory]
    [InlineData("ok", HttpStatusCode.OK)]
    [InlineData("missing", HttpStatusCode.NotFound)]
    [InlineData("taken", HttpStatusCode.Conflict)]
    [InlineData("invalid", HttpStatusCode.BadRequest)]
    public async Task EveryCaseIsAnsweredWithItsStatusOnEveryPath(string request, HttpStatusCode expected)
    {
        // Arrange
        await using var app = await StartHostAsync();
        using var client = app.GetTestClient();
        string[] paths = ["/minimal", "/outcome-controller/typed", "/outcome-controller/action", "/outcome-controller/action-async"];

        // Act
        var statuses = new List<HttpStatusCode>();
        foreach (var path in paths)
        {
            using var response = await client.GetAsync(new Uri($"{path}/{request}", UriKind.Relative), CancellationToken);
            statuses.Add(response.StatusCode);
        }

        // Assert
        statuses.ShouldAllBe(status => status == expected);
    }

    [Theory]
    [InlineData("/minimal-success")]
    [InlineData("/outcome-controller/success")]
    [InlineData("/outcome-controller/success-async")]
    public async Task AnOutcomeWithoutAValueIsAnsweredWithNoContent(string path)
    {
        // Arrange
        await using var app = await StartHostAsync();
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task ACreatedOutcomeIsAnsweredWithTheLocationOfTheRoute()
    {
        // Arrange
        await using var app = await StartHostAsync();
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PostAsync(new Uri("/minimal", UriKind.Relative), content: null, CancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.Location.ShouldNotBeNull().AbsolutePath.ShouldBe("/minimal/ok");
    }

    [Fact]
    public async Task AFailedOutcomeHasTheSameBodyAsAFailedResult()
    {
        // Arrange
        await using var app = await StartHostAsync();
        using var client = app.GetTestClient();

        // Act
        var outcomeBody = await ReadProblemAsync(client, "/minimal/missing");
        var resultBody = await ReadProblemAsync(client, "/result");

        // Assert
        outcomeBody.ShouldBe(resultBody);
    }

    [Theory]
    [InlineData("/minimal/{request}", "get", "200")]
    [InlineData("/minimal", "post", "201")]
    [InlineData("/minimal-success", "get", "204")]
    [InlineData("/outcome-controller/typed/{request}", "get", "200")]
    public async Task TheErrorsOfTheOutcomeAreDocumentedWithoutADeclaration(string path, string verb, string success)
    {
        // Arrange
        await using var app = await StartHostAsync();

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ResponseCodes(document, path, verb).ShouldBe([success, "400", "404", "409", "500"]);
    }

    [Theory]
    [InlineData("/forgotten/ok")]
    [InlineData("/forgotten/missing")]
    [InlineData("/outcome-controller/forgotten/ok")]
    [InlineData("/outcome-controller/forgotten/missing")]
    public async Task AnOutcomeThatIsReturnedWithoutAConversionIsAServerErrorOfItsOwnEndpoint(string path)
    {
        // Arrange
        await using var app = await StartHostAsync(
            host =>
            {
                host.UseProblemDetailsHandling();
                host.MapGet("/forgotten/{request}", (string request) => Reserve(request));
            },
            services => services.AddProblemDetailsHandling());
        using var client = app.GetTestClient();

        // Act
        using var forgotten = await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);
        using var other = await client.GetAsync(new Uri("/minimal/ok", UriKind.Relative), CancellationToken);
        using var document = await ReadDocumentAsync(app);

        // Assert
        forgotten.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        other.StatusCode.ShouldBe(HttpStatusCode.OK);
        ResponseCodes(document, "/forgotten/{request}", "get").ShouldBe(["200", "500"]);
    }

    [Fact]
    public async Task TheSharedBadRequestIsDocumentedAsAValidationProblem()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
            host.MapGet("/problem", () => new Outcome<int, ProblemError>(1).ToIResult()));

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ResponseCodes(document, "/problem", "get").ShouldBe(["200", "400", "500"]);
        document.RootElement
            .GetProperty("paths").GetProperty("/problem").GetProperty("get").GetProperty("responses").GetProperty("400")
            .GetProperty("content").GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString()
            .ShouldBe("#/components/schemas/HttpValidationProblemDetails");
    }

    [Fact]
    public async Task AnOutcomeThatCanCarryAnyErrorDocumentsOnlyTheValidationProblem()
    {
        // Arrange
        await using var app = await StartHostAsync(host =>
            host.MapGet("/any", () => new Outcome<int, Error>(1).ToIResult()));

        // Act
        using var document = await ReadDocumentAsync(app);

        // Assert
        ResponseCodes(document, "/any", "get").ShouldBe(["200", "400", "500"]);
    }

    [Fact]
    public void AnErrorRecordWithoutADeclaredTypeIsReportedByName()
    {
        // Act
        var exception = Should.Throw<InvalidOperationException>(() => DeclaredErrorTypes.Of(typeof(IncompleteError)).ToList());

        // Assert
        exception.Message.ShouldContain(nameof(Forgotten));
    }

    [Fact]
    public void TheErrorRecordsOfNestedBaseRecordsAreFound() =>
        DeclaredErrorTypes.Of(typeof(NestedError)).ShouldBe([ErrorType.Forbidden, ErrorType.Conflict], ignoreOrder: true);

#if NET11_0_OR_GREATER
    [Fact]
    public void TheErrorRecordsOfAUnionAreFound() =>
        DeclaredErrorTypes.Of(typeof(UnionError)).ShouldBe([ErrorType.NotFound, ErrorType.Forbidden, ErrorType.Conflict], ignoreOrder: true);

    private union UnionError(SeatMissing, NestedError);
#endif

    private static async Task<WebApplication> StartHostAsync(
        Action<WebApplication>? mapEndpoints = null,
        Action<IServiceCollection>? addServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();
        builder.Services.AddControllers().AddApplicationPart(typeof(OutcomeHttpExtensionsTests).Assembly);
        addServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapControllers();
        app.MapGet("/minimal/{request}", (string request) => Reserve(request).ToIResult()).WithName("GetSeat");
        app.MapPost("/minimal", () => Reserve("ok").ToCreatedAtRouteHttpResult("GetSeat", _ => new { request = "ok" }));
        app.MapGet("/minimal-success", () => Cancel().ToIResult());
        app.MapGet("/result", () => Result.Failure<Seat>(new SeatMissing()).ToIResult());
        mapEndpoints?.Invoke(app);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        return app;
    }

    private static async Task<string> ReadProblemAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        using var problem = JsonDocument.Parse(body);

        return string.Join(Environment.NewLine, problem.RootElement.EnumerateObject()
            .Where(static member => member.Name != "traceId")
            .Select(static member => member.ToString()));
    }

    private static async Task<JsonDocument> ReadDocumentAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonDocument.Parse(await client.GetStringAsync(documentUri, CancellationToken));
    }

    private static string[] ResponseCodes(JsonDocument document, string path, string verb) =>
        [.. document.RootElement
            .GetProperty("paths").GetProperty(path).GetProperty(verb).GetProperty("responses")
            .EnumerateObject()
            .Select(static response => response.Name)
            .Order()];

    internal static Outcome<Seat, SeatError> Reserve(string request) => request switch
    {
        "missing" => new Outcome<Seat, SeatError>(new SeatMissing()),
        "taken" => new Outcome<Seat, SeatError>(new SeatTaken()),
        "invalid" => new Outcome<Seat, SeatError>(new ValidationError([Error.Validation("Seat.Invalid", "The seat is invalid.")])),
        _ => new Outcome<Seat, SeatError>(new Seat(1)),
    };

    internal static Outcome<Success, SeatError> Cancel() => new Success();

    public sealed record Seat(int Number);

    public abstract record SeatError(string Code, string Description) : Error(Code, Description);

    [ErrorType(ErrorType.NotFound)]
    public sealed record SeatMissing() : SeatError("Seat.Missing", "The seat does not exist.");

    [ErrorType(ErrorType.Conflict)]
    public sealed record SeatTaken() : SeatError("Seat.Taken", "The seat is taken.");

    [ErrorType(ErrorType.Problem)]
    public sealed record ProblemError() : Error("Problem", "A business rule failed.");

    public abstract record IncompleteError(string Code, string Description) : Error(Code, Description);

    public sealed record Forgotten() : IncompleteError("Forgotten", "Forgotten");

    [ErrorType(ErrorType.Forbidden)]
    public record NestedError() : Error("Nested", "Nested");

    [ErrorType(ErrorType.Conflict)]
    public sealed record DeeperError : NestedError;
}

[ApiController]
[Route("outcome-controller")]
public sealed class OutcomeController : ControllerBase
{
    [HttpGet("typed/{request}")]
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "MVC does not route to static methods.")]
    public Results<Ok<OutcomeHttpExtensionsTests.Seat>, ProblemHttpResult<OutcomeHttpExtensionsTests.SeatError>> Typed(string request) =>
        OutcomeHttpExtensionsTests.Reserve(request).ToIResult();

    [HttpGet("action/{request}")]
    public IActionResult Action(string request) => OutcomeHttpExtensionsTests.Reserve(request).ToActionResult(this);

    [HttpGet("action-async/{request}")]
    public Task<IActionResult> ActionAsync(string request) =>
        Task.FromResult(OutcomeHttpExtensionsTests.Reserve(request)).ToActionResultAsync(this);

    [HttpGet("forgotten/{request}")]
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "MVC does not route to static methods.")]
    public Outcome<OutcomeHttpExtensionsTests.Seat, OutcomeHttpExtensionsTests.SeatError> Forgotten(string request) =>
        OutcomeHttpExtensionsTests.Reserve(request);

    [HttpGet("success")]
    public IActionResult NoValue() => OutcomeHttpExtensionsTests.Cancel().ToActionResult(this);

    [HttpGet("success-async")]
    public Task<IActionResult> NoValueAsync() => Task.FromResult(OutcomeHttpExtensionsTests.Cancel()).ToActionResultAsync(this);
}
