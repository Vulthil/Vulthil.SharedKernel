using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins how a generated OpenAPI document describes the logins of an application, and which of them an operation accepts. The
/// tests with several authentication schemes send a request with each login, so the document and the real answers stay the same.
/// </summary>
public sealed class SecuritySchemeOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Bearer = "Bearer";
    private const string ApiKey = "ApiKey";
    private const string Session = "Session";

    private static readonly Dictionary<string, (Action<IEndpointConventionBuilder> Authorize, string[] Accepted)> _schemes = new(StringComparer.Ordinal)
    {
        ["the default scheme"] = (static endpoint => endpoint.RequireAuthorization(), [Bearer]),
        ["a policy with a claim"] = (static endpoint => endpoint.RequireAuthorization(static policy => policy.RequireClaim(ClaimTypes.Name)), [Bearer]),
        ["the scheme of the attribute"] = (static endpoint => endpoint.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = ApiKey }), [ApiKey]),
        ["two schemes of the attribute"] = (static endpoint => endpoint.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = $"{Bearer},{ApiKey}" }), [Bearer, ApiKey]),
        ["the scheme of a policy"] = (static endpoint => endpoint.RequireAuthorization(static policy => policy.AddAuthenticationSchemes(ApiKey).RequireAuthenticatedUser()), [ApiKey]),
        ["the schemes of two policies"] = (
            static endpoint => endpoint
                .RequireAuthorization(static policy => policy.AddAuthenticationSchemes(ApiKey).RequireAuthenticatedUser())
                .RequireAuthorization(static policy => policy.AddAuthenticationSchemes(Bearer).RequireAuthenticatedUser()),
            [Bearer, ApiKey]),
    };

    public static TheoryData<string> SchemeCases => [.. _schemes.Keys];

    [Theory]
    [MemberData(nameof(SchemeCases))]
    public async Task AnOperationHasOnlyTheLoginsThatItAccepts(string schemeCase)
    {
        // Arrange
        var (authorize, expected) = _schemes[schemeCase];
        await using var app = await StartAsync(authorize, static options => AddLogins(options, Bearer, ApiKey));

        // Act
        var document = await ReadDocumentAsync(app);
        var accepted = await FindAcceptedSchemesAsync(app);

        // Assert
        accepted.ShouldBe(expected);
        LoginsOf(document).ShouldBe(accepted);
    }

    [Fact]
    public async Task TheNameOfALoginFindsItsSchemeInAnyCase()
    {
        // Arrange
        await using var app = await StartAsync(
            static endpoint => endpoint.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = ApiKey }),
            static options => AddLogins(options, "bearer", "apikey"));

        // Act
        var document = await ReadDocumentAsync(app);

        // Assert
        LoginsOf(document).ShouldBe(["apikey"]);
    }

    [Fact]
    public async Task AnOperationHasEveryLoginWhenItsSchemeHasNone()
    {
        // Arrange
        await using var app = await StartAsync(
            static endpoint => endpoint.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = Session }),
            static options => AddLogins(options, Bearer, ApiKey));

        // Act
        var document = await ReadDocumentAsync(app);

        // Assert
        LoginsOf(document).ShouldBe([Bearer, ApiKey]);
    }

    [Fact]
    public async Task AnOperationHasEveryLoginWhenTheDefaultSchemeHasNone()
    {
        // Arrange
        await using var app = await StartAsync(
            static endpoint => endpoint.RequireAuthorization(),
            static options => AddLogins(options, Bearer, ApiKey),
            static authentication => authentication.DefaultScheme = Session);

        // Act
        var document = await ReadDocumentAsync(app);

        // Assert
        LoginsOf(document).ShouldBe([Bearer, ApiKey]);
    }

    [Fact]
    public async Task ALoginWithTheNameOfNoSchemeStaysNextToTheDefaultScheme()
    {
        // Arrange
        await using var app = await StartAsync(static endpoint => endpoint.RequireAuthorization(), static options => AddLogins(options, Bearer, "oidc", ApiKey));

        // Act
        var document = await ReadDocumentAsync(app);

        // Assert
        LoginsOf(document).ShouldBe([Bearer, "oidc"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OpenApiSpecVersion.OpenApi3_0)]
    public async Task TheFunctionDescribesTheLoginWithTheServicesOfTheApplication(OpenApiSpecVersion? version)
    {
        // Arrange
        await using var app = await StartAsync(static endpoint => endpoint.RequireAuthorization(), options =>
        {
            options.OpenApiVersion = version ?? options.OpenApiVersion;
            options.AddSecurityScheme("oauth", static services => new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.OAuth2,
                Flows = new OpenApiOAuthFlows
                {
                    ClientCredentials = new OpenApiOAuthFlow
                    {
                        TokenUrl = new Uri($"{services.GetRequiredService<LoginServer>().Address}/token"),
                        Scopes = new Dictionary<string, string>(StringComparer.Ordinal) { ["orders"] = "The orders" },
                    },
                },
            });
        });

        // Act
        var document = await ReadDocumentAsync(app);

        // Assert
        var login = document["components"]!["securitySchemes"]!.AsObject().ShouldHaveSingleItem();
        login.Key.ShouldBe("oauth");
        ((string?)login.Value!["type"]).ShouldBe("oauth2");
        ((string?)login.Value["flows"]!["clientCredentials"]!["tokenUrl"]).ShouldBe("https://login.test/token");
        LoginsOf(document).ShouldBe(["oauth"]);
    }

    [Fact]
    public async Task TwoDocumentsEachHaveTheirOwnLogin()
    {
        // Arrange
        await using var app = await StartAsync(
            static endpoint => endpoint.RequireAuthorization(),
            static options => AddLogins(options, Bearer),
            configureServices: static services => services.AddOpenApiServices("v2", static options => AddLogins(options, "oidc")));

        // Act
        var first = await ReadDocumentAsync(app);
        var second = await ReadDocumentAsync(app, "v2");

        // Assert
        LoginsOf(first).ShouldBe([Bearer]);
        LoginsOf(second).ShouldBe(["oidc"]);
    }

    [Fact]
    public async Task TwoLoginsWithOneNameAreAnError()
    {
        // Arrange
        await using var app = await StartAsync(static _ => { }, static options => AddLogins(options, Bearer, Bearer));

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(() => ReadDocumentAsync(app));

        // Assert
        exception.Message.ShouldContain("'Bearer'");
    }

    [Fact]
    public async Task AFunctionThatFailsGivesNoDocument()
    {
        // Arrange
        await using var app = await StartAsync(static _ => { }, static options => options.AddSecurityScheme("oauth", static _ => throw new UriFormatException("No login server")));

        // Act
        var exception = await Should.ThrowAsync<UriFormatException>(() => ReadDocumentAsync(app));

        // Assert
        exception.Message.ShouldBe("No login server");
    }

    [Fact]
    public void ALoginNeedsANameAndAFunction()
    {
        // Arrange
        var options = new OpenApiOptions();

        // Act & Assert
        Should.Throw<ArgumentNullException>(() => ((OpenApiOptions)null!).AddSecurityScheme(Bearer, static _ => new OpenApiSecurityScheme()));
        Should.Throw<ArgumentException>(() => options.AddSecurityScheme(" ", static _ => new OpenApiSecurityScheme()));
        Should.Throw<ArgumentNullException>(() => options.AddSecurityScheme(Bearer, null!));
    }

    private static void AddLogins(OpenApiOptions options, params string[] names)
    {
        foreach (var name in names)
        {
            options.AddSecurityScheme(name, static _ => new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" });
        }
    }

    private static string[] LoginsOf(JsonNode document) =>
        [.. document["paths"]!["/orders"]!["get"]!["security"]!.AsArray().Select(static login => login!.AsObject().ShouldHaveSingleItem().Key)];

    private static async Task<WebApplication> StartAsync(
        Action<IEndpointConventionBuilder> authorize,
        Action<OpenApiOptions> configure,
        Action<AuthenticationOptions>? configureAuthentication = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new LoginServer("https://login.test"));
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(configureAuthentication ?? (static options => options.DefaultScheme = Bearer))
            .AddScheme<AuthenticationSchemeOptions, HeaderLogin>(Bearer, null)
            .AddScheme<AuthenticationSchemeOptions, HeaderLogin>(ApiKey, null)
            .AddScheme<AuthenticationSchemeOptions, HeaderLogin>(Session, null);
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, configure);
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        authorize(app.MapGet("/orders", static () => TypedResults.Ok(1)));
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        return app;
    }

    private static async Task<string[]> FindAcceptedSchemesAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        var accepted = new List<string>();
        foreach (var scheme in new[] { Bearer, ApiKey, Session })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/orders");
            request.Headers.Add(HeaderLogin.Header, scheme);
            using var answer = await client.SendAsync(request, CancellationToken);
            if (answer.StatusCode == HttpStatusCode.OK)
            {
                accepted.Add(scheme);
            }
        }

        return [.. accepted];
    }

    private static async Task<JsonNode> ReadDocumentAsync(WebApplication app, string name = DependencyInjection.DefaultDocumentName)
    {
        using var client = app.GetTestClient();

        return JsonNode.Parse(await client.GetStringAsync(new Uri($"/openapi/{name}.json", UriKind.Relative), CancellationToken))!;
    }

    private sealed record LoginServer(string Address);

    /// <summary>
    /// Accepts a request whose header has the name of the scheme.
    /// </summary>
    private sealed class HeaderLogin(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Header = "X-Login";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[Header] != Scheme.Name)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "customer")], Scheme.Name));

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }
}
