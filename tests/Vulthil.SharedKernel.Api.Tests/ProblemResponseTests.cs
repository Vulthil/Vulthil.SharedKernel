using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text.Json.Nodes;
using FluentValidation.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.SharedKernel.Application;
using Vulthil.SharedKernel.Exceptions;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Sends real requests through a test server, so the problem bodies a client receives are pinned: a controller and a
/// minimal API endpoint answer the same error with the same body, and an exception that carries an error is answered
/// like a failed result with that error.
/// </summary>
public sealed class ProblemResponseTests : BaseUnitTestCase
{
    private const string UnexpectedMessage = "sensitive internal detail";
    private const string ErrorPagePath = "/error-page";
    private const string ServerErrorPagePath = "/server-error-page";
    private const string StatusCodePagePath = "/status";
    private const string BrokenStatusCodePagePath = "/broken-status";
    private const string ErrorPage = "<h1>Something went wrong</h1>";

    internal static readonly Error WidgetNotFound = Error.NotFound("Widget.NotFound", "Widget 1 was not found.");
    private static readonly Error WidgetGone = Error.Conflict("Widget.Gone", "Widget 1 is gone.");
    private static readonly Error WidgetBroken = Error.Failure("Widget.Broken", "Widget 1 is broken.");
    internal static readonly ValidationError InvalidWidget = new([
        Error.Validation("Widget.NameRequired", "Name is required.") with { Field = "Name" },
        Error.Validation("Widget.SizeNotPositive", "Size must be positive.") with { Field = "Size" },
    ]);
    private static readonly ValidationFailure NameMissing = new("Name", "Name is required.") { ErrorCode = "NotEmptyValidator" };

    private static readonly LogLine HandlerWarning = new(typeof(GlobalExceptionHandler).FullName, LogLevel.Warning);
    private static readonly LogLine HandlerError = new(typeof(GlobalExceptionHandler).FullName, LogLevel.Error);
    private static readonly LogLine MiddlewareError = new(typeof(ExceptionHandlerMiddleware).FullName, LogLevel.Error);

    private readonly CapturingLoggerProvider _logs = new();
    private WebApplication? _app;
    private HttpClient? _client;

    private HttpClient Client => _client ?? throw new InvalidOperationException("The test server is not started.");

    protected override async ValueTask InitializeAsyncCore()
    {
        _app = await StartServerAsync(Environments.Production);
        _client = _app.GetTestClient();
    }

    private async Task<WebApplication> StartServerAsync(
        string environment,
        Action<IServiceCollection>? configureServices = null,
        Action<WebApplication>? configurePipeline = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(_logs);
        builder.Services.AddProblemDetailsHandling();
        builder.Services.AddControllers().AddApplicationPart(typeof(ProblemResponseTests).Assembly);
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        (configurePipeline ?? (static app => app.UseProblemDetailsHandling())).Invoke(app);
        app.MapControllers();
        app.MapGet("/minimal/not-found", () => WidgetNotFound.ToIResult());
        app.MapGet("/minimal/gone", () => WidgetGone.ToIResult());
        app.MapGet("/minimal/validation", () => InvalidWidget.ToIResult());
        app.MapGet("/minimal/name-missing", () => Result.Failure<string>(new ValidationError([Error.Validation(NameMissing.ErrorCode, NameMissing.ErrorMessage) with { Field = NameMissing.PropertyName }])).ToIResult());
        app.MapPost("/minimal/widgets", (NewWidget widget) => TypedResults.Ok(widget));
        app.MapGet("/throws/domain", IResult () => throw new WidgetGoneException());
        app.MapGet("/throws/not-found", IResult () => throw new WidgetNotFoundException());
        app.MapGet("/throws/invalid", IResult () => throw new WidgetInvalidException());
        app.MapGet("/throws/broken", IResult () => throw new WidgetBrokenException());
        app.MapGet("/throws/bad-request", IResult () => throw new BadHttpRequestException(UnexpectedMessage));
        app.MapGet("/throws/bad-request-not-found", IResult () => throw new BadHttpRequestException(UnexpectedMessage, StatusCodes.Status404NotFound));
        app.MapGet("/throws/validation", IResult () => throw new CommandValidationException([NameMissing]));
        app.MapGet("/throws/unexpected", IResult () => throw new InvalidOperationException(UnexpectedMessage));
        app.MapGet("/throws/domain/{name}", IResult (string name) => throw new WidgetGoneException());
        app.MapGet(StatusCodePagePath, (int code) => TypedResults.Problem(statusCode: code));
        app.MapGet(BrokenStatusCodePagePath, IResult () => throw new WidgetBrokenException());
        app.MapGet(ErrorPagePath, () => TypedResults.Content(ErrorPage, MediaTypeNames.Text.Html));
        app.MapGet(ServerErrorPagePath, () => TypedResults.Content(ErrorPage, MediaTypeNames.Text.Html, statusCode: StatusCodes.Status500InternalServerError));

        await app.StartAsync(CancellationToken);

        return app;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _logs.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("not-found")]
    [InlineData("validation")]
    public async Task AControllerAndAMinimalApiEndpointAnswerTheSameErrorWithTheSameBody(string error)
    {
        // Act
        var minimal = await GetProblemAsync($"/minimal/{error}");
        var controller = await GetProblemAsync($"/mvc/{error}");

        // Assert
        Assert.Equal(minimal.Status, controller.Status);
        Assert.True(JsonNode.DeepEquals(minimal.Body, controller.Body), $"minimal: {minimal.Body}{Environment.NewLine}controller: {controller.Body}");
    }

    [Fact]
    public async Task AControllerAnswersAnErrorWithTheCompleteProblemBody()
    {
        // Act
        var problem = await GetProblemAsync("/mvc/not-found");

        // Assert
        Assert.Equal(StatusCodes.Status404NotFound, problem.Status);
        Assert.Equal("application/problem+json", problem.ContentType);
        Assert.Equal("Not Found", (string?)problem.Body["title"]);
        Assert.NotNull(problem.Body["type"]);
        Assert.Equal(WidgetNotFound.Description, (string?)problem.Body["detail"]);
        Assert.NotNull(problem.Body[WidgetNotFound.Code]);
        Assert.Equal("GET /mvc/not-found", problem.Instance);
        Assert.False(string.IsNullOrEmpty(problem.RequestId));
    }

    [Fact]
    public async Task AControllerAnswersAValidationErrorWithItsDetailAndItsMessagesAndCodesByField()
    {
        // Act
        var problem = await GetProblemAsync("/mvc/validation");

        // Assert
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        Assert.Equal(InvalidWidget.Description, (string?)problem.Body["detail"]);
        Assert.Equal("Name is required.", (string?)problem.Body["errors"]?["Name"]?[0]);
        Assert.Equal("Size must be positive.", (string?)problem.Body["errors"]?["Size"]?[0]);
        Assert.Equal("Widget.NameRequired", (string?)problem.Body["errorCodes"]?["Name"]?[0]);
        Assert.Equal("Widget.SizeNotPositive", (string?)problem.Body["errorCodes"]?["Size"]?[0]);
    }

    [Fact]
    public async Task AControllerAnswersANonValidationErrorWithItsMessageAndCodeInBothErrorMaps()
    {
        // Act
        var problem = await GetProblemAsync("/mvc/not-found");

        // Assert
        Assert.Equal(WidgetNotFound.Description, (string?)problem.Body["errors"]?[""]?[0]);
        Assert.Equal(WidgetNotFound.Code, (string?)problem.Body["errorCodes"]?[""]?[0]);
        Assert.Equal(WidgetNotFound.Description, (string?)problem.Body[WidgetNotFound.Code]?[0]);
    }

    [Theory]
    [InlineData("/throws/domain", "/minimal/gone", StatusCodes.Status409Conflict)]
    [InlineData("/throws/not-found", "/minimal/not-found", StatusCodes.Status404NotFound)]
    public async Task ADomainExceptionIsAnsweredLikeAFailedResultWithItsError(string throwingPath, string returningPath, int expectedStatus)
    {
        // Act
        var thrown = await GetProblemAsync(throwingPath);
        var returned = await GetProblemAsync(returningPath);

        // Assert
        Assert.Equal(expectedStatus, thrown.Status);
        Assert.True(JsonNode.DeepEquals(returned.Body, thrown.Body), $"returned: {returned.Body}{Environment.NewLine}thrown: {thrown.Body}");
    }

    [Fact]
    public async Task ACommandValidationExceptionIsAnsweredWithTheValidationProblemOfAFailedResult()
    {
        // Act
        var thrown = await GetProblemAsync("/throws/validation");
        var returned = await GetProblemAsync("/minimal/name-missing");

        // Assert
        Assert.Equal(StatusCodes.Status400BadRequest, thrown.Status);
        Assert.True(JsonNode.DeepEquals(returned.Body, thrown.Body), $"returned: {returned.Body}{Environment.NewLine}thrown: {thrown.Body}");
        Assert.Equal(NameMissing.ErrorMessage, (string?)thrown.Body["errors"]?[NameMissing.PropertyName]?[0]);
        Assert.Equal(NameMissing.ErrorCode, (string?)thrown.Body["errorCodes"]?[NameMissing.PropertyName]?[0]);
    }

    [Fact]
    public async Task AnyOtherExceptionIsAnsweredWithTheGenericServerErrorWithoutItsMessage()
    {
        // Act
        var problem = await GetProblemAsync("/throws/unexpected");

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.Status);
        Assert.Equal("An unexpected error occurred", (string?)problem.Body["title"]);
        Assert.DoesNotContain(UnexpectedMessage, problem.Body.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExceptionAnsweredWithAClientErrorIsLoggedAsAWarning()
    {
        // Act
        await GetProblemAsync("/throws/domain");

        // Assert
        var entry = Assert.Single(_logs.EntriesFor<GlobalExceptionHandler>());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<WidgetGoneException>(entry.Exception);
    }

    [Fact]
    public async Task AnUnexpectedExceptionIsLoggedAsAnError()
    {
        // Act
        await GetProblemAsync("/throws/unexpected");

        // Assert
        var entry = Assert.Single(_logs.EntriesFor<GlobalExceptionHandler>());
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
    }

    [Theory]
    [InlineData("/throws/not-found", MediaTypeNames.Text.Html, StatusCodes.Status404NotFound)]
    [InlineData("/throws/not-found", MediaTypeNames.Application.Octet, StatusCodes.Status404NotFound)]
    [InlineData("/throws/bad-request-not-found", MediaTypeNames.Text.Html, StatusCodes.Status404NotFound)]
    [InlineData("/throws/bad-request-not-found", MediaTypeNames.Application.Octet, StatusCodes.Status404NotFound)]
    [InlineData("/throws/domain", MediaTypeNames.Text.Html, StatusCodes.Status409Conflict)]
    [InlineData("/throws/unexpected", MediaTypeNames.Text.Html, StatusCodes.Status500InternalServerError)]
    public async Task AClientThatDoesNotAcceptJsonGetsTheStatusCodeOfTheExceptionWithAnEmptyBody(string path, string accept, int expectedStatus)
    {
        // Act
        var answer = await GetAsync(Client, path, accept);

        // Assert
        Assert.Equal(expectedStatus, answer.Status);
        Assert.Empty(answer.Body);
        Assert.Single(_logs.EntriesFor<GlobalExceptionHandler>());
    }

    [Theory]
    [InlineData("/throws/not-found", StatusCodes.Status404NotFound)]
    [InlineData("/throws/domain", StatusCodes.Status409Conflict)]
    public async Task AnErrorPageOfTheAppAnswersAClientThatDoesNotAcceptJson(string path, int expectedStatus)
    {
        // Arrange
        await using var server = await StartServerAsync(Environments.Production, UseErrorPage);
        using var client = server.GetTestClient();

        // Act
        var answer = await GetAsync(client, path, MediaTypeNames.Text.Html);

        // Assert
        Assert.Equal(expectedStatus, answer.Status);
        Assert.Equal(ErrorPage, answer.Body);
        Assert.Equal([HandlerWarning], _logs.ProblemLines);
    }

    [Theory]
    [InlineData("/throws/domain", LogLevel.Warning)]
    [InlineData("/throws/unexpected", LogLevel.Error)]
    public async Task TheProblemAndTheLogNameTheFailedPathWhenTheAppHasAnErrorPage(string path, LogLevel expectedLevel)
    {
        // Arrange
        await using var server = await StartServerAsync(Environments.Production, UseErrorPage);
        using var client = server.GetTestClient();

        // Act
        var problem = await GetProblemAsync(client, path);

        // Assert
        Assert.Equal($"GET {path}", problem.Instance);
        var entry = Assert.Single(_logs.EntriesFor<GlobalExceptionHandler>());
        Assert.Equal(expectedLevel, entry.Level);
        Assert.Contains($"GET {path}", entry.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost/", "throws/domain/a%20b")]
    [InlineData("http://localhost/shop/", "throws/domain")]
    public async Task TheInstanceIsTheSameWithAndWithoutAnErrorPage(string baseAddress, string path)
    {
        // Arrange
        await using var server = await StartServerAsync(Environments.Production);
        await using var serverWithErrorPage = await StartServerAsync(Environments.Production, UseErrorPage);
        server.GetTestServer().BaseAddress = new Uri(baseAddress);
        serverWithErrorPage.GetTestServer().BaseAddress = new Uri(baseAddress);
        using var client = server.GetTestClient();
        using var clientWithErrorPage = serverWithErrorPage.GetTestClient();

        // Act
        var problem = await GetProblemAsync(client, path);
        var problemWithErrorPage = await GetProblemAsync(clientWithErrorPage, path);

        // Assert
        Assert.Equal($"GET /{path}", problem.Instance);
        Assert.Equal(problem.Instance, problemWithErrorPage.Instance);
    }

    [Fact]
    public async Task TheProblemOfAStatusCodePageNamesTheFailedPath()
    {
        // Arrange
        await using var server = await StartServerAsync(
            Environments.Production,
            configurePipeline: static app => app.UseProblemDetailsHandling().UseStatusCodePagesWithReExecute(StatusCodePagePath, "?code={0}"));
        using var client = server.GetTestClient();

        // Act
        var problem = await GetProblemAsync(client, "/missing");

        // Assert
        Assert.Equal(StatusCodes.Status404NotFound, problem.Status);
        Assert.Equal("GET /missing", problem.Instance);
    }

    [Fact]
    public async Task TheProblemAndTheLogNameTheFailedPathWhenTheStatusCodePageThrows()
    {
        // Arrange
        await using var server = await StartServerAsync(
            Environments.Production,
            configurePipeline: static app => app.UseStatusCodePagesWithReExecute(BrokenStatusCodePagePath).UseExceptionHandler());
        using var client = server.GetTestClient();

        // Act
        var problem = await GetProblemAsync(client, "/missing");

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.Status);
        Assert.Equal("GET /missing", problem.Instance);
        Assert.Contains("GET /missing", Assert.Single(_logs.EntriesFor<GlobalExceptionHandler>()).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/throws/invalid", MediaTypeNames.Application.Json, StatusCodes.Status400BadRequest)]
    [InlineData("/throws/invalid", MediaTypeNames.Text.Html, StatusCodes.Status400BadRequest)]
    [InlineData("/throws/bad-request", MediaTypeNames.Application.Json, StatusCodes.Status400BadRequest)]
    [InlineData("/throws/bad-request", MediaTypeNames.Text.Html, StatusCodes.Status400BadRequest)]
    [InlineData("/throws/not-found", MediaTypeNames.Application.Json, StatusCodes.Status404NotFound)]
    [InlineData("/throws/not-found", MediaTypeNames.Text.Html, StatusCodes.Status404NotFound)]
    [InlineData("/throws/bad-request-not-found", MediaTypeNames.Application.Json, StatusCodes.Status404NotFound)]
    [InlineData("/throws/bad-request-not-found", MediaTypeNames.Text.Html, StatusCodes.Status404NotFound)]
    [InlineData("/throws/domain", MediaTypeNames.Application.Json, StatusCodes.Status409Conflict)]
    [InlineData("/throws/domain", MediaTypeNames.Text.Html, StatusCodes.Status409Conflict)]
    public async Task AClientErrorIsLoggedOnlyAsAWarningForEveryClient(string path, string accept, int expectedStatus)
    {
        // Act
        var answer = await GetAsync(Client, path, accept);

        // Assert
        Assert.Equal(expectedStatus, answer.Status);
        Assert.Equal([HandlerWarning], _logs.ProblemLines);
    }

    [Theory]
    [InlineData("/throws/broken")]
    [InlineData("/throws/unexpected")]
    public async Task AServerErrorIsLoggedOnceAsAnErrorForAClientThatAcceptsJson(string path)
    {
        // Act
        var answer = await GetAsync(Client, path, MediaTypeNames.Application.Json);

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, answer.Status);
        Assert.Equal([HandlerError], _logs.ProblemLines);
    }

    [Theory]
    [InlineData("/throws/broken")]
    [InlineData("/throws/unexpected")]
    public async Task AServerErrorIsAlsoLoggedByTheMiddlewareForAClientThatDoesNotAcceptJson(string path)
    {
        // Act
        var answer = await GetAsync(Client, path, MediaTypeNames.Text.Html);

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, answer.Status);
        Assert.Equal([HandlerError, MiddlewareError], _logs.ProblemLines);
    }

    [Fact]
    public async Task AClientErrorThatTheErrorPageAnswersWithAServerErrorIsLoggedAsAnError()
    {
        // Arrange
        await using var server = await StartServerAsync(
            Environments.Production,
            services => services.Configure<ExceptionHandlerOptions>(options => options.ExceptionHandlingPath = ServerErrorPagePath));
        using var client = server.GetTestClient();

        // Act
        var answer = await GetAsync(client, "/throws/domain", MediaTypeNames.Text.Html);

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, answer.Status);
        Assert.Equal([HandlerWarning, MiddlewareError], _logs.ProblemLines);
    }

    [Fact]
    public async Task ASecondExceptionHandlerAnswersAClientThatDoesNotAcceptJsonAndTheClientErrorIsLoggedOnlyAsAWarning()
    {
        // Arrange
        await using var server = await StartServerAsync(Environments.Production, services => services.AddExceptionHandler<ErrorPageExceptionHandler>());
        using var client = server.GetTestClient();

        // Act
        var answer = await GetAsync(client, "/throws/domain", MediaTypeNames.Text.Html);

        // Assert
        Assert.Equal(StatusCodes.Status409Conflict, answer.Status);
        Assert.Equal(ErrorPage, answer.Body);
        Assert.Equal([HandlerWarning], _logs.ProblemLines);
    }

    [Theory]
    [InlineData(MediaTypeNames.Application.Json)]
    [InlineData(MediaTypeNames.Text.Html)]
    public async Task ASuppressDiagnosticsCallbackOfTheAppDecidesWhatTheMiddlewareLogs(string accept)
    {
        // Arrange
        await using var server = await StartServerAsync(
            Environments.Production,
            services => services.Configure<ExceptionHandlerOptions>(options => options.SuppressDiagnosticsCallback = _ => false));
        using var client = server.GetTestClient();

        // Act
        await GetAsync(client, "/throws/domain", accept);

        // Assert
        Assert.Equal([HandlerWarning, MiddlewareError], _logs.ProblemLines);
    }

    [Theory]
    [InlineData("/minimal/widgets", "application/json", StatusCodes.Status400BadRequest)]
    [InlineData("/minimal/widgets", null, StatusCodes.Status415UnsupportedMediaType)]
    [InlineData("/mvc/widgets", "application/json", StatusCodes.Status400BadRequest)]
    [InlineData("/mvc/widgets", null, StatusCodes.Status415UnsupportedMediaType)]
    public async Task ARequestThatCannotBeReadGetsTheSameStatusCodeInDevelopmentAsInProduction(string path, string? contentType, int expectedStatus)
    {
        // Arrange
        await using var developmentServer = await StartServerAsync(Environments.Development);
        using var developmentClient = developmentServer.GetTestClient();

        // Act
        var development = await PostMalformedJsonAsync(developmentClient, path, contentType);
        var production = await PostMalformedJsonAsync(Client, path, contentType);

        // Assert
        Assert.Equal(expectedStatus, production.Status);
        Assert.Equal(expectedStatus, development.Status);
        Assert.Equal(expectedStatus, (int?)development.Body["status"]);
        Assert.Equal("application/problem+json", development.ContentType);
        Assert.Equal($"POST {path}", development.Instance);
        Assert.False(string.IsNullOrEmpty(development.RequestId));
    }

    [Fact]
    public async Task MalformedJsonIsAnsweredInDevelopmentWithoutTheExceptionMessageAndLoggedAsAWarning()
    {
        // Arrange
        await using var developmentServer = await StartServerAsync(Environments.Development);
        using var developmentClient = developmentServer.GetTestClient();

        // Act
        var problem = await PostMalformedJsonAsync(developmentClient, "/minimal/widgets", "application/json");

        // Assert
        Assert.Equal("Bad Request", (string?)problem.Body["title"]);
        Assert.Equal(["status", "title", "type"], problem.Body.Select(member => member.Key).Order(StringComparer.Ordinal));
        var entry = Assert.Single(_logs.EntriesFor<GlobalExceptionHandler>());
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<BadHttpRequestException>(entry.Exception);
    }

    private static void UseErrorPage(IServiceCollection services)
        => services.Configure<ExceptionHandlerOptions>(options => options.ExceptionHandlingPath = ErrorPagePath);

    private Task<CapturedProblem> GetProblemAsync(string path) => GetProblemAsync(Client, path);

    private static async Task<CapturedProblem> GetProblemAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

        return await ReadProblemAsync(response);
    }

    private static async Task<(int Status, string Body)> GetAsync(HttpClient client, string path, string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        using var response = await client.SendAsync(request, CancellationToken);

        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
    }

    private static async Task<CapturedProblem> PostMalformedJsonAsync(HttpClient client, string path, string? contentType)
    {
        using var content = new StringContent("""{ "name": """);
        content.Headers.ContentType = contentType is null ? null : new MediaTypeHeaderValue(contentType);
        using var response = await client.PostAsync(new Uri(path, UriKind.Relative), content, CancellationToken);

        return await ReadProblemAsync(response);
    }

    private static async Task<CapturedProblem> ReadProblemAsync(HttpResponseMessage response)
    {
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(CancellationToken))!.AsObject();

        var instance = (string?)body["instance"];
        var requestId = (string?)body["requestId"];
        body.Remove("instance");
        body.Remove("requestId");
        body.Remove("traceId");

        return new CapturedProblem((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, body, instance, requestId);
    }

    private sealed record CapturedProblem(int Status, string? ContentType, JsonObject Body, string? Instance, string? RequestId);

    public sealed record NewWidget(string Name);

    public sealed class WidgetGoneException() : DomainException(WidgetGone);

    public sealed class WidgetNotFoundException() : DomainException(WidgetNotFound);

    public sealed class WidgetInvalidException() : DomainException(InvalidWidget);

    public sealed class WidgetBrokenException() : DomainException(WidgetBroken);

    private sealed class ErrorPageExceptionHandler : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            await httpContext.Response.WriteAsync(ErrorPage, cancellationToken);

            return true;
        }
    }

    private sealed record CapturedLog(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed record LogLine(string? Category, LogLevel Level);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> _entries = new();

        public IEnumerable<CapturedLog> EntriesFor<TCategory>()
            => _entries.Where(entry => entry.Category == typeof(TCategory).FullName);

        public IEnumerable<LogLine> ProblemLines
            => _entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => new LogLine(entry.Category, entry.Level));

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue(new CapturedLog(category, logLevel, formatter(state, exception), exception));
        }
    }
}

/// <summary>
/// The controller side of <see cref="ProblemResponseTests"/>. MVC discovers only top-level public controllers, so it
/// cannot be nested in the test class.
/// </summary>
[ApiController]
[Route("mvc")]
public sealed class ProblemResponseTestsController : ControllerBase
{
    [HttpGet("not-found")]
    public IActionResult WidgetIsMissing() => ProblemResponseTests.WidgetNotFound.ToActionResult(this);

    [HttpGet("validation")]
    public IActionResult WidgetIsInvalid() => ProblemResponseTests.InvalidWidget.ToActionResult(this);

    [HttpPost("widgets")]
    public IActionResult AddWidget(ProblemResponseTests.NewWidget widget) => Ok(widget);
}
