using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Http.Tests;

/// <summary>
/// Sends an error through a real <c>Vulthil.SharedKernel.Api</c> endpoint and reads the answer with this package, so the
/// writer and the reader of the problem response are pinned together: the error that goes out comes back.
/// </summary>
public sealed class RoundTripTests : BaseUnitTestCase
{
    private static readonly Dictionary<string, Error> _errors = new Error[]
    {
        Error.Failure("Ticket.Failure", "The printer is on fire."),
        Error.Problem("Ticket.Problem", "The show is over."),
        Error.Problem("Ticket.ProblemWithField", "This row is closed.") with { Field = "Row" },
        Error.Validation("Ticket.Validation", "A ticket needs a name."),
        Error.Validation("Ticket.ValidationWithField", "A ticket needs a name.") with { Field = "Name" },
        Error.Validation("title", "A code can have the name of a problem member."),
        Error.NotFound("Ticket.NotFound", "There is no ticket 1."),
        Error.Conflict("Ticket.Conflict", "The ticket is sold."),
        Error.Conflict("Ticket.ConflictWithField", "The seat is taken.") with { Field = "Seat" },
        Error.Unauthorized("Ticket.Unauthorized", "Log in first."),
        Error.Forbidden("Ticket.Forbidden", "This is not your ticket."),
    }.ToDictionary(static error => error.Code, StringComparer.Ordinal);

    private static readonly ValidationError _invalidTicket = new([
        Error.Validation("Name.Required", "A name is required.") with { Field = "Name" },
        Error.Validation("Name.TooShort", "A name has two letters.") with { Field = "Name" },
        Error.Validation("Row.Closed", "The row is closed.") with { Field = "Row" },
        Error.Validation("Ticket.Strange", "The ticket is strange."),
    ]);

    private WebApplication? _app;
    private HttpClient? _client;

    private HttpClient Client => _client ?? throw new InvalidOperationException("The test server is not started.");

    public static TheoryData<string> ErrorCodes => [.. _errors.Keys];

    protected override async ValueTask InitializeAsyncCore()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetailsHandling();

        _app = builder.Build();
        _app.UseProblemDetailsHandling();
        _app.MapGet("/errors/{code}", (string code) => Result.Failure<Ticket>(_errors[code]).ToIResult());
        _app.MapGet("/invalid", () => Result.Failure(_invalidTicket).ToIResult());
        _app.MapGet("/one-invalid", () => Result.Failure(new ValidationError([_errors["Ticket.ValidationWithField"]])).ToIResult());
        _app.MapGet("/value", () => Result.Success(new Ticket(7, "Ada")).ToIResult());
        _app.MapGet("/no-value", () => Result.Success().ToIResult());
        _app.MapGet("/null-value", () => TypedResults.Text("null", "application/json"));
        _app.MapGet("/throws", IResult () => throw new InvalidOperationException("secret"));
        _app.MapGet("/tickets/{state}", (string state) => Find(state).ToIResult());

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
    [MemberData(nameof(ErrorCodes))]
    public async Task TheErrorThatGoesOutComesBack(string code)
    {
        // Act
        var result = await Get($"/errors/{code}").ToResultAsync<Ticket>(CancellationToken);

        // Assert
        result.Error.ShouldBe(_errors[code]);
    }

    [Theory]
    [MemberData(nameof(ErrorCodes))]
    public async Task TheErrorThatGoesOutComesBackFromTheStatusCodeAndTheBody(string code)
    {
        // Arrange
        using var response = await Get($"/errors/{code}");
        var body = await response.Content.ReadAsStringAsync(CancellationToken);

        // Act
        var error = HttpErrors.FromResponse(response.StatusCode, body);

        // Assert
        error.ShouldBe(_errors[code]);
    }

    [Fact]
    public async Task AValidationErrorComesBackWithEveryInnerError()
    {
        // Act
        var result = await Get("/invalid").ToResultAsync(CancellationToken);

        // Assert
        result.Error.ShouldBe(_invalidTicket);
    }

    [Fact]
    public async Task AValidationErrorWithOneInnerErrorStaysAValidationError()
    {
        // Act
        var result = await Get("/one-invalid").ToResultAsync(CancellationToken);

        // Assert
        result.Error.ShouldBeOfType<ValidationError>().Errors.ShouldBe([_errors["Ticket.ValidationWithField"]]);
    }

    [Fact]
    public async Task AValueComesBack()
    {
        // Act
        var result = await Get("/value").ToResultAsync<Ticket>(CancellationToken);

        // Assert
        result.Value.ShouldBe(new Ticket(7, "Ada"));
    }

    [Fact]
    public async Task ASuccessWithoutAValueComesBack()
    {
        // Act
        var result = await Get("/no-value").ToResultAsync(CancellationToken);

        // Assert
        result.IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData("/no-value")]
    [InlineData("/null-value")]
    public async Task ASuccessWithoutTheExpectedValueIsAFailure(string path)
    {
        // Act
        var result = await Get(path).ToResultAsync<Ticket>(CancellationToken);

        // Assert
        result.Error.Code.ShouldBe(HttpErrors.EmptyBodyCode);
    }

    [Fact]
    public async Task AnUnexpectedExceptionOfTheServiceIsAFailureWithItsStatusCode()
    {
        // Act
        var result = await Get("/throws").ToResultAsync(CancellationToken);

        // Assert
        result.Error.ShouldBe(Error.Failure("Http.500", "An unexpected error occurred"));
    }

    [Fact]
    public async Task ARouteThatDoesNotExistIsNotFound()
    {
        // Act
        var result = await Get("/nowhere").ToResultAsync(CancellationToken);

        // Assert
        result.Error.ShouldBe(Error.NotFound("Http.404", "Not Found"));
    }

    [Fact]
    public async Task APublicErrorComesBackAsItsOwnRecord()
    {
        // Act
        var outcome = await Get("/tickets/sold").ToOutcomeAsync<Ticket, TicketError>(ToUnavailable, CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new Service.Sold("Ada", new DateOnly(2026, 12, 24)));
    }

    [Fact]
    public async Task APublicErrorKeepsItsField()
    {
        // Act
        var outcome = await Get("/tickets/closed-row").ToOutcomeAsync<Ticket, TicketError>(ToUnavailable, CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new RowClosed(4) { Field = "Row" });
    }

    [Fact]
    public async Task APublicErrorThatTakesItsCodeAndDescriptionGetsThemBack()
    {
        // Act
        var outcome = await Get("/tickets/other").ToOutcomeAsync<Ticket, TicketError>(ToUnavailable, CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new OtherReason("Ticket.Rain", "It rains.", 3));
    }

    [Fact]
    public async Task APublicErrorComesBackInAnOutcomeWithoutAValue()
    {
        // Act
        var outcome = await Get("/tickets/sold").ToOutcomeAsync<TicketError>(ToUnavailable, CancellationToken);

        // Assert
        outcome.Error.ShouldBeOfType<Service.Sold>().Buyer.ShouldBe("Ada");
    }

    [Fact]
    public async Task AClientCanDeclareItsOwnCopyOfAPublicError()
    {
        // Act
        var outcome = await Get("/tickets/sold").ToOutcomeAsync<Ticket, ClientCopy.Sold>(static _ => new ClientCopy.Sold("nobody"), CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new ClientCopy.Sold("Ada"));
    }

    [Fact]
    public async Task AValidationErrorComesBackInAnOutcome()
    {
        // Act
        var outcome = await Get("/invalid").ToOutcomeAsync<Ticket, TicketError>(ToUnavailable, CancellationToken);

        // Assert
        outcome.Error.ShouldBe(_invalidTicket);
    }

    [Theory]
    [InlineData("/tickets/private", "Ticket.Private", ErrorType.Forbidden)]
    [InlineData("/errors/Ticket.NotFound", "Ticket.NotFound", ErrorType.NotFound)]
    [InlineData("/errors/Ticket.Validation", "Ticket.Validation", ErrorType.Validation)]
    [InlineData("/nowhere", "Http.404", ErrorType.NotFound)]
    public async Task TheCallerChoosesTheErrorForAFailureThatIsNotAPublicRecordOfTheList(string path, string code, ErrorType errorType)
    {
        // Arrange
        Error? unlisted = null;

        // Act
        var outcome = await Get(path).ToOutcomeAsync<Ticket, TicketError>(
            error =>
            {
                unlisted = error;
                return new Unavailable();
            },
            CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new Unavailable());
        unlisted.ShouldNotBeNull().Code.ShouldBe(code);
        unlisted.Type.ShouldBe(errorType);
    }

    [Fact]
    public async Task APublicRecordThatTheListDoesNotHaveIsUnlisted()
    {
        // Act
        var outcome = await Get("/tickets/closed-row").ToOutcomeAsync<Ticket, ClientCopy.Sold>(static error => new ClientCopy.Sold(error.Code), CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new ClientCopy.Sold("Ticket.RowClosed"));
    }

    [Fact]
    public async Task AnOutcomeWithAValueComesBack()
    {
        // Act
        var outcome = await Get("/tickets/free").ToOutcomeAsync<Ticket, TicketError>(ToUnavailable, CancellationToken);

        // Assert
        outcome.Value.ShouldBe(new Ticket(1, "free"));
    }

    [Fact]
    public async Task TheOptionsOfTheServiceAndTheClientDecideTheJson()
    {
        // Arrange
        var options = new JsonSerializerOptions(JsonSerializerOptions.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Converters = { new JsonStringEnumConverter() },
        };
        await using var app = await StartWithOptionsAsync(options);
        using var client = app.GetTestClient();

        // Act
        var outcome = await client.GetAsync(new Uri("/refused", UriKind.Relative), CancellationToken)
            .ToOutcomeAsync<Ticket, TicketError>(ToUnavailable, options, CancellationToken);

        // Assert
        outcome.Error.ShouldBe(new Refused(RefusalReason.TooLate) { Field = "SoldAt" });
    }

#if NET11_0_OR_GREATER
    [Theory]
    [InlineData("/tickets/sold", nameof(Service.Sold))]
    [InlineData("/tickets/closed-row", nameof(RowClosed))]
    [InlineData("/nowhere", nameof(Unavailable))]
    public async Task APublicErrorComesBackInAUnion(string path, string record)
    {
        // Act
        var outcome = await Get(path).ToOutcomeAsync<Ticket, UnionError>(static _ => (InnerUnion)new Unavailable(), CancellationToken);

        // Assert
        outcome.Error.GetType().Name.ShouldBe(record);
    }

    private union InnerUnion(RowClosed, Unavailable);

    private union UnionError(Service.Sold, InnerUnion);
#endif

    private Task<HttpResponseMessage> Get(string path) => Client.GetAsync(new Uri(path, UriKind.Relative), CancellationToken);

    private static async Task<WebApplication> StartWithOptionsAsync(JsonSerializerOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = options.PropertyNamingPolicy;
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var app = builder.Build();
        app.MapGet("/refused", () => new Refused(RefusalReason.TooLate) { Field = "SoldAt" }.ToIResult());
        await app.StartAsync(CancellationToken);

        return app;
    }

    private static TicketError ToUnavailable(Error error) => new Unavailable();

    private static Outcome<Ticket, TicketError> Find(string state) => state switch
    {
        "sold" => new Outcome<Ticket, TicketError>(new Service.Sold("Ada", new DateOnly(2026, 12, 24))),
        "closed-row" => new Outcome<Ticket, TicketError>(new RowClosed(4) { Field = "Row" }),
        "other" => new Outcome<Ticket, TicketError>(new OtherReason("Ticket.Rain", "It rains.", 3)),
        "private" => new Outcome<Ticket, TicketError>(new Private("internal-7")),
        _ => new Outcome<Ticket, TicketError>(new Ticket(1, state)),
    };

    public sealed record Ticket(int Number, string Name);

    public enum RefusalReason
    {
        None = 0,
        TooLate = 1,
    }

    public abstract record TicketError(string Code, string Description) : Error(Code, Description);

    public static class Service
    {
        [PublicError]
        [ErrorType(ErrorType.Conflict)]
        public sealed record Sold(string Buyer, DateOnly SoldOn) : TicketError("Ticket.Sold", $"{Buyer} has this ticket.");
    }

    [PublicError]
    [ErrorType(ErrorType.Problem)]
    public sealed record RowClosed(int Row) : TicketError("Ticket.RowClosed", $"Row {Row} is closed.");

    [PublicError]
    [ErrorType(ErrorType.Failure)]
    public sealed record OtherReason(string Code, string Description, int Level) : TicketError(Code, Description);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record Refused(RefusalReason RefusalReason) : TicketError("Ticket.Refused", "Refused.");

    [ErrorType(ErrorType.Forbidden)]
    public sealed record Private(string InternalId) : TicketError("Ticket.Private", "You cannot see this ticket.");

    [ErrorType(ErrorType.Failure)]
    public sealed record Unavailable() : TicketError("Ticket.Unavailable", "The box office is closed.");

    public static class ClientCopy
    {
        [PublicError]
        [ErrorType(ErrorType.Conflict)]
        public sealed record Sold(string Buyer) : Error("Client.Sold", $"Sold to {Buyer}.");
    }
}
