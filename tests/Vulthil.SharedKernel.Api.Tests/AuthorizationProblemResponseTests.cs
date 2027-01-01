using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the body of a request that authorization refuses. <see cref="WebApplication"/> adds the authorization middleware in
/// front of the middleware of the application when the application does not add it, so each test runs in every order.
/// </summary>
public sealed class AuthorizationProblemResponseTests : BaseUnitTestCase
{
    private const string OwnBody = "no login, no order";

    public enum AuthorizationPlace
    {
        AddedByWebApplication,
        AfterProblemDetails,
        BeforeProblemDetails,
    }

    public static MatrixTheoryData<AuthorizationPlace, string> EveryPlaceAndScheme => new(
        Enum.GetValues<AuthorizationPlace>(),
        [BearerTokenDefaults.AuthenticationScheme, CookieAuthenticationDefaults.AuthenticationScheme]);

    public static TheoryData<AuthorizationPlace> EveryPlace => new(Enum.GetValues<AuthorizationPlace>());

    public static MatrixTheoryData<AuthorizationPlace, bool> EveryPlaceAndOrder => new(Enum.GetValues<AuthorizationPlace>(), [true, false]);

    [Theory]
    [MemberData(nameof(EveryPlaceAndScheme))]
    public async Task ARequestWithoutALoginGetsTheWholeProblem(AuthorizationPlace place, string scheme)
    {
        // Arrange
        await using var app = await StartAsync(place, services => AddLogin(services, scheme));

        foreach (var path in new[] { "/minimal", "/controller/closed", "/controller/filter" })
        {
            // Act
            using var answer = await SendAsync(app, path);

            // Assert
            await ShouldBeProblemAsync(answer, HttpStatusCode.Unauthorized, "Unauthorized", path);
            answer.Headers.WwwAuthenticate.ToString().ShouldBe(scheme == BearerTokenDefaults.AuthenticationScheme ? "Bearer" : string.Empty);
        }
    }

    [Theory]
    [MemberData(nameof(EveryPlaceAndScheme))]
    public async Task AUserWithoutRightsGetsTheWholeProblem(AuthorizationPlace place, string scheme)
    {
        // Arrange
        await using var app = await StartAsync(place, services => AddLogin(services, scheme));

        foreach (var path in new[] { "/minimal/admin", "/controller/admin", "/controller/admin-filter" })
        {
            // Act
            using var answer = await SendAsync(app, path, withLogin: true);

            // Assert
            await ShouldBeProblemAsync(answer, HttpStatusCode.Forbidden, "Forbidden", path);
        }
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task ACookieLoginStillRedirectsToItsLoginPage(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(place, static services => AddLogin(services, CookieAuthenticationDefaults.AuthenticationScheme));

        // Act
        using var answer = await SendAsync(app, "/page");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        answer.Headers.Location!.PathAndQuery.ShouldBe("/Account/Login?ReturnUrl=%2Fpage");
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task ABodyOfTheAuthenticationSchemeStays(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(place, static services => services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, LoginWithBody>("own", null));

        // Act
        using var answer = await SendAsync(app, "/minimal");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBe(OwnBody);
    }

    [Theory]
    [MemberData(nameof(EveryPlaceAndOrder))]
    public async Task AResultHandlerOfTheApplicationStillRuns(AuthorizationPlace place, bool registerFirst)
    {
        // Arrange
        await using var app = await StartAsync(
            place,
            static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme),
            servicesBefore: services => AddResultHandler(services, registerFirst),
            servicesAfter: services => AddResultHandler(services, !registerFirst));

        // Act
        using var answer = await SendAsync(app, "/minimal");

        // Assert
        answer.Headers.GetValues(OwnResultHandler.Header).ShouldHaveSingleItem();
        await ShouldBeProblemAsync(answer, HttpStatusCode.Unauthorized, "Unauthorized", "/minimal");
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task AClientThatDoesNotAcceptJsonGetsNoJson(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(place, static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme));

        // Act
        using var answer = await SendAsync(app, "/minimal", accept: "text/plain");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        answer.Content.Headers.ContentType!.MediaType.ShouldBe("text/plain");
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldStartWith("Status Code: 401; Unauthorized");
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task AnEndpointWithoutStatusCodePagesKeepsItsEmptyAnswer(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(place, static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme));

        // Act
        using var answer = await SendAsync(app, "/no-status-code-pages");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task AnExceptionOfAnAuthorizationHandlerGetsAProblemToo(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(place, static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme));

        // Act
        using var answer = await SendAsync(app, "/broken-policy");

        // Assert
        await ShouldBeProblemAsync(answer, HttpStatusCode.InternalServerError, "An unexpected error occurred", "/broken-policy");
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task AnExceptionOfAnAuthorizationHandlerGetsTheErrorPageOfTheApplication(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(
            place,
            static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme),
            servicesAfter: static services => services.Configure<ExceptionHandlerOptions>(static options => options.ExceptionHandlingPath = "/error-page"));

        // Act
        using var answer = await SendAsync(app, "/broken-policy", accept: "text/html");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBe("error page");
    }

    [Theory]
    [MemberData(nameof(EveryPlace))]
    public async Task AStatusCodePageOfTheApplicationAnswersARefusedRequest(AuthorizationPlace place)
    {
        // Arrange
        await using var app = await StartAsync(
            place,
            static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme),
            servicesAfter: static services => services.Configure<StatusCodePagesOptions>(static options => options.HandleAsync = static context =>
            {
                context.HttpContext.Request.Path = "/refused-page";
                context.HttpContext.SetEndpoint(null);

                return context.Next(context.HttpContext);
            }),
            useProblemDetails: static app => app.UseProblemDetailsHandling().Use(static (context, next) =>
                context.Request.Path == "/refused-page" ? context.Response.WriteAsync("refused page", context.RequestAborted) : next(context)));

        // Act
        using var answer = await SendAsync(app, "/minimal");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBe("refused page");
    }

    [Fact]
    public async Task WithoutTheMiddlewareTheAnswerStaysEmpty()
    {
        // Arrange
        await using var app = await StartAsync(
            AuthorizationPlace.AddedByWebApplication,
            static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme),
            useProblemDetails: static _ => { });

        // Act
        using var answer = await SendAsync(app, "/minimal");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithTheMiddlewareInABranchTheOtherAnswersStayEmpty()
    {
        // Arrange
        await using var app = await StartAsync(
            AuthorizationPlace.AddedByWebApplication,
            static services => AddLogin(services, BearerTokenDefaults.AuthenticationScheme),
            useProblemDetails: static app => app.UseWhen(static context => context.Request.Path.StartsWithSegments("/controller", StringComparison.Ordinal), static branch => branch.UseProblemDetailsHandling()));

        // Act
        using var answer = await SendAsync(app, "/minimal");

        // Assert
        answer.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHostWithoutWebApplicationGetsTheWholeProblemInBothOrders(bool authorizationFirst)
    {
        // Arrange
        using var host = new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(static services =>
                {
                    services.AddLogging(static logging => logging.AddSimpleConsole().AddFilter(static level => level == LogLevel.Critical));
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddProblemDetailsHandling();
                    AddLogin(services, BearerTokenDefaults.AuthenticationScheme);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    _ = authorizationFirst ? app.UseAuthorization().UseProblemDetailsHandling() : app.UseProblemDetailsHandling().UseAuthorization();
                    app.UseEndpoints(static endpoints => endpoints.MapGet("/minimal", static () => TypedResults.Ok(1)).RequireAuthorization());
                }))
            .Build();
        await host.StartAsync(CancellationToken);
        using var client = host.GetTestClient();

        // Act
        using var answer = await client.GetAsync(new Uri("/minimal", UriKind.Relative), CancellationToken);

        // Assert
        await ShouldBeProblemAsync(answer, HttpStatusCode.Unauthorized, "Unauthorized", "/minimal");
    }

    private static async Task ShouldBeProblemAsync(HttpResponseMessage answer, HttpStatusCode statusCode, string title, string path)
    {
        answer.StatusCode.ShouldBe(statusCode);
        answer.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = JsonNode.Parse(await answer.Content.ReadAsStringAsync(CancellationToken))!;
        ((int?)problem["status"]).ShouldBe((int)statusCode);
        ((string?)problem["title"]).ShouldBe(title);
        ((string?)problem["type"]).ShouldNotBeNullOrEmpty();
        ((string?)problem["instance"]).ShouldBe($"GET {path}");
        ((string?)problem["requestId"]).ShouldNotBeNullOrEmpty();
        ((string?)problem["traceId"]).ShouldNotBeNullOrEmpty();
    }

    private static void AddLogin(IServiceCollection services, string scheme)
    {
        var authentication = services.AddAuthentication(scheme);
        _ = scheme == BearerTokenDefaults.AuthenticationScheme ? authentication.AddBearerToken(scheme) : authentication.AddCookie(scheme);
    }

    private static void AddResultHandler(IServiceCollection services, bool add)
    {
        if (add)
        {
            services.AddSingleton<IAuthorizationMiddlewareResultHandler, OwnResultHandler>();
        }
    }

    private static async Task<WebApplication> StartAsync(
        AuthorizationPlace place,
        Action<IServiceCollection> addLogin,
        Action<IServiceCollection>? servicesBefore = null,
        Action<IServiceCollection>? servicesAfter = null,
        Action<IApplicationBuilder>? useProblemDetails = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        // The server gives a request a trace identifier only when a logger listens.
        builder.Logging.ClearProviders().AddSimpleConsole().AddFilter(static level => level == LogLevel.Critical);
        servicesBefore?.Invoke(builder.Services);
        builder.Services.AddProblemDetailsHandling();
        builder.Services.AddAuthorization();
        addLogin(builder.Services);
        builder.Services.AddControllers().ConfigureApplicationPartManager(static parts =>
        {
            parts.FeatureProviders.Clear();
            parts.FeatureProviders.Add(new OrderControllers());
        });
        servicesAfter?.Invoke(builder.Services);

        var app = builder.Build();
        if (place == AuthorizationPlace.BeforeProblemDetails)
        {
            app.UseAuthentication().UseAuthorization();
        }

        (useProblemDetails ?? (static app => app.UseProblemDetailsHandling())).Invoke(app);
        if (place == AuthorizationPlace.AfterProblemDetails)
        {
            app.UseAuthentication().UseAuthorization();
        }

        app.MapPost("/login", static () => TypedResults.SignIn(new ClaimsPrincipal(new ClaimsIdentity("test"))));
        app.MapGet("/minimal", static () => TypedResults.Ok(1)).RequireAuthorization();
        app.MapGet("/minimal/admin", static () => TypedResults.Ok(1)).RequireAuthorization(static policy => policy.RequireRole("admin"));
        app.MapGet("/page", static () => "page").RequireAuthorization();
        app.MapGet("/no-status-code-pages", static () => TypedResults.Ok(1)).RequireAuthorization().WithMetadata(new SkipStatusCodePagesAttribute());
        app.MapGet("/broken-policy", static () => TypedResults.Ok(1)).RequireAuthorization(static policy => policy.AddRequirements(new BrokenRequirement()));
        app.MapGet("/error-page", static () => "error page");
        app.MapControllers();
        await app.StartAsync(CancellationToken);

        return app;
    }

    private static async Task<HttpResponseMessage> SendAsync(WebApplication app, string path, bool withLogin = false, string? accept = null)
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (accept is not null)
        {
            request.Headers.Accept.ParseAdd(accept);
        }

        if (withLogin)
        {
            using var login = await client.PostAsync(new Uri("/login", UriKind.Relative), null, CancellationToken);
            if (login.Headers.TryGetValues("Set-Cookie", out var cookies))
            {
                request.Headers.Add("Cookie", cookies.Single().Split(';')[0]);
            }
            else
            {
                var token = JsonNode.Parse(await login.Content.ReadAsStringAsync(CancellationToken))!["accessToken"];
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (string?)token);
            }
        }

        return await client.SendAsync(request, CancellationToken);
    }

    private sealed class LoginWithBody(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

        protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            await base.HandleChallengeAsync(properties);
            await Response.WriteAsync(OwnBody, Context.RequestAborted);
        }
    }

    private sealed class OwnResultHandler : IAuthorizationMiddlewareResultHandler
    {
        public const string Header = "X-Own-Result-Handler";

        private readonly AuthorizationMiddlewareResultHandler _default = new();

        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
        {
            context.Response.Headers[Header] = "1";

            return _default.HandleAsync(next, context, policy, authorizeResult);
        }
    }

    private sealed class BrokenRequirement : AuthorizationHandler<BrokenRequirement>, IAuthorizationRequirement
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, BrokenRequirement requirement) =>
            throw new InvalidOperationException("The rights are not available.");
    }

    private sealed class OrderControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(typeof(OrderController)));
    }

    [ApiController]
    private sealed class OrderController : ControllerBase
    {
        [Authorize]
        [HttpGet("/controller/closed")]
        public ActionResult<int> Closed() => Ok(1);

        [Authorize(Roles = "admin")]
        [HttpGet("/controller/admin")]
        public ActionResult<int> Admin() => Ok(1);

        [TypeFilter<ClosedFilter>]
        [HttpGet("/controller/filter")]
        public ActionResult<int> Filter() => Ok(1);

        [TypeFilter<AdminFilter>]
        [HttpGet("/controller/admin-filter")]
        public ActionResult<int> AdminByFilter() => Ok(1);
    }

    private sealed class ClosedFilter() : AuthorizeFilter(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

    private sealed class AdminFilter() : AuthorizeFilter(new AuthorizationPolicyBuilder().RequireRole("admin").Build());
}
