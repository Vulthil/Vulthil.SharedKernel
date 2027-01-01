using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins which operations of a generated OpenAPI document need a login, and which ones can refuse a user. Each case also
/// sends the requests, so the document and the real answers of ASP.NET Core stay the same.
/// </summary>
public sealed class OperationAuthorizationOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Policy = "Shop";
    private const string AdminPolicy = "Admins";

    private static readonly AuthorizationPolicy _policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    private static readonly AuthorizationPolicy _adminPolicy = new AuthorizationPolicyBuilder().RequireRole("admin").Build();

    private static readonly Dictionary<string, Case> _closed = new(StringComparer.Ordinal)
    {
        ["[Authorize] on the endpoint"] = new(static app => app.MapGet("/orders", [Authorize] static () => 1)),
        ["[Authorize] with a policy name"] = new(static app => app.MapGet("/orders", [Authorize(Policy)] static () => 1)),
        ["[Authorize] with a role"] = new(static app => app.MapGet("/orders", [Authorize(Roles = "admin")] static () => 1)),
        ["[Authorize] with the name of a policy with a role"] = new(static app => app.MapGet("/orders", [Authorize(AdminPolicy)] static () => 1)),
        ["two times [Authorize]"] = new(static app => app.MapGet("/orders", [Authorize] [Authorize(AdminPolicy)] static () => 1)),
        ["RequireAuthorization on the endpoint"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization()),
        ["RequireAuthorization with a policy name"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(Policy)),
        ["RequireAuthorization with a policy"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(_policy)),
        ["RequireAuthorization with a policy builder"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(static policy => policy.RequireClaim("shop"))),
        ["RequireAuthorization with a policy with a role"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(_adminPolicy)),
        ["RequireAuthorization with an own requirement"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(static policy => policy.AddRequirements(new OwnRequirement()))),
        ["RequireAuthorization with a policy that lets nobody in"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(static policy => policy.RequireAssertion(static _ => false))),
        ["RequireAuthorization with a default policy with a role"] = new(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(), static services => services.Configure<AuthorizationOptions>(static options => options.DefaultPolicy = _adminPolicy)),
        ["a policy in the metadata"] = new(static app => app.MapGet("/orders", static () => 1).WithMetadata(_policy)),
        ["requirement data"] = new(static app => app.MapGet("/orders", [RequiresLogin] static () => 1)),
        ["requirement data on [Authorize]"] = new(static app => app.MapGet("/orders", [RequiresAdmin] static () => 1)),
        ["RequireAuthorization on the group"] = new(static app => app.MapGroup("").RequireAuthorization().MapGet("/orders", static () => 1)),
        ["RequireAuthorization with a policy name on the group"] = new(static app => app.MapGroup("").RequireAuthorization(Policy).MapGet("/orders", static () => 1)),
        ["RequireAuthorization with a policy on the group"] = new(static app => app.MapGroup("").RequireAuthorization(_policy).MapGet("/orders", static () => 1)),
        ["RequireAuthorization with a policy builder on the group"] = new(static app => app.MapGroup("").RequireAuthorization(static policy => policy.RequireClaim("shop")).MapGet("/orders", static () => 1)),
        ["RequireAuthorization on the group of the group"] = new(static app => app.MapGroup("").RequireAuthorization().MapGroup("").MapGet("/orders", static () => 1)),
        ["a fallback policy"] = new(static app => app.MapGet("/orders", static () => 1), AddFallbackPolicy),
        ["a fallback policy with a role"] = new(static app => app.MapGet("/orders", static () => 1), static services => services.Configure<AuthorizationOptions>(static options => options.FallbackPolicy = _adminPolicy)),
        ["a fallback policy with a role next to [Authorize]"] = new(static app => app.MapGet("/orders", [Authorize] static () => 1), static services => services.Configure<AuthorizationOptions>(static options => options.FallbackPolicy = _adminPolicy)),
        ["a fallback policy of another provider"] = new(static app => app.MapGet("/orders", static () => 1), static services => services.AddSingleton<IAuthorizationPolicyProvider, ClosedPolicyProvider>()),
        ["[Authorize] on the controller"] = new(static app => app.MapControllers(), static services => AddController<ClosedController>(services)),
        ["[Authorize] with a policy name on the controller"] = new(static app => app.MapControllers(), static services => AddController<PolicyController>(services)),
        ["[Authorize] on the action"] = new(static app => app.MapControllers(), static services => AddController<ClosedActionController>(services)),
        ["requirement data on the controller"] = new(static app => app.MapControllers(), static services => AddController<RequirementController>(services)),
        ["RequireAuthorization on all controllers"] = new(static app => app.MapControllers().RequireAuthorization(), static services => AddController<BareController>(services)),
        ["RequireAuthorization on the group of the controllers"] = new(static app => app.MapGroup("").RequireAuthorization(_policy).MapControllers(), static services => AddController<BareController>(services)),
        ["an authorization filter for all controllers"] = new(static app => app.MapControllers(), static services => AddController<BareController>(services).AddMvcOptions(static options => options.Filters.Add(new AuthorizeFilter()))),
        ["an authorization filter with a policy for all controllers"] = new(static app => app.MapControllers(), static services => AddController<BareController>(services).AddMvcOptions(static options => options.Filters.Add(new AuthorizeFilter(_policy)))),
        ["an authorization filter with a role for all controllers"] = new(static app => app.MapControllers(), static services => AddController<BareController>(services).AddMvcOptions(static options => options.Filters.Add(new AuthorizeFilter(AdminPolicy)))),
        ["an authorization filter with a role next to [Authorize]"] = new(static app => app.MapControllers(), static services => AddController<ClosedController>(services).AddMvcOptions(static options => options.Filters.Add(new AuthorizeFilter(_adminPolicy)))),
        ["controllers in an open group and in a closed group"] = new(static app =>
        {
            app.MapGroup("/open").MapControllers();
            app.MapGroup("").RequireAuthorization().MapControllers();
        }, static services => AddController<BareController>(services)),
        ["a fallback policy for a controller"] = new(static app => app.MapControllers(), static services =>
        {
            AddController<BareController>(services);
            AddFallbackPolicy(services);
        }),
    };

    private static readonly Dictionary<string, Case> _open = new(StringComparer.Ordinal)
    {
        ["no authorization"] = new(static app => app.MapGet("/orders", static () => 1)),
        ["[AllowAnonymous] next to [Authorize]"] = new(static app => app.MapGet("/orders", [Authorize, AllowAnonymous] static () => 1)),
        ["AllowAnonymous in a closed group"] = new(static app => app.MapGroup("").RequireAuthorization().MapGet("/orders", static () => 1).AllowAnonymous()),
        ["AllowAnonymous on the group of a closed endpoint"] = new(static app => app.MapGroup("").AllowAnonymous().MapGet("/orders", static () => 1).RequireAuthorization()),
        ["AllowAnonymous next to requirement data"] = new(static app => app.MapGet("/orders", [RequiresLogin] static () => 1).AllowAnonymous()),
        ["AllowAnonymous with a fallback policy"] = new(static app => app.MapGet("/orders", static () => 1).AllowAnonymous(), AddFallbackPolicy),
        ["a controller without authorization"] = new(static app => app.MapControllers(), static services => AddController<BareController>(services)),
        ["[AllowAnonymous] on an action of a closed controller"] = new(static app => app.MapControllers(), static services => AddController<OpenActionController>(services)),
        ["AllowAnonymous on all controllers"] = new(static app => app.MapControllers().AllowAnonymous(), static services => AddController<ClosedController>(services)),
        ["[AllowAnonymous] with an authorization filter"] = new(static app => app.MapControllers(), static services => AddController<OpenActionController>(services).AddMvcOptions(static options => options.Filters.Add(new AuthorizeFilter()))),
        ["controllers in a closed group and in an open group"] = new(static app =>
        {
            app.MapGroup("/closed").RequireAuthorization().MapControllers();
            app.MapGroup("").MapControllers();
        }, static services => AddController<BareController>(services)),
        ["a filter that allows everyone with an authorization filter"] = new(static app => app.MapControllers(), static services => AddController<BareController>(services).AddMvcOptions(static options =>
        {
            options.Filters.Add(new AuthorizeFilter());
            options.Filters.Add(new AllowAnonymousFilter());
        })),
    };

    private readonly ConcurrentQueue<string> _warnings = [];

    public static TheoryData<string> ClosedCases => [.. _closed.Keys];

    public static TheoryData<string> OpenCases => [.. _open.Keys];

    [Theory]
    [MemberData(nameof(ClosedCases))]
    public async Task AnOperationThatRefusesARequestWithoutALoginHasTheLoginAndTheAnswer(string closedCase)
    {
        // Arrange
        await using var app = await StartAsync(_closed[closedCase]);

        // Act
        var (statusCode, document) = await ReadAsync(app);

        // Assert
        statusCode.ShouldBe(HttpStatusCode.Unauthorized);
        LoginsOf(document).ShouldBe(["bearer"]);
        ProblemOf(document, "401").ShouldBe("#/components/schemas/ProblemDetails");
    }

    [Theory]
    [MemberData(nameof(ClosedCases))]
    public async Task OnlyAnOperationThatRefusesAUserWithoutRightsHasTheForbiddenAnswer(string closedCase)
    {
        // Arrange
        await using var app = await StartAsync(_closed[closedCase]);

        // Act
        var (statusCode, document) = await ReadAsync(app, withLogin: true);

        // Assert
        statusCode.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Forbidden);
        ProblemOf(document, "403").ShouldBe(statusCode == HttpStatusCode.Forbidden ? "#/components/schemas/ProblemDetails" : null);
    }

    [Theory]
    [MemberData(nameof(OpenCases))]
    public async Task AnOperationThatAcceptsARequestWithoutALoginHasNoLoginAndNoAnswerForIt(string openCase)
    {
        // Arrange
        await using var app = await StartAsync(_open[openCase]);

        // Act
        var (statusCode, document) = await ReadAsync(app);

        // Assert
        statusCode.ShouldBe(HttpStatusCode.OK);
        LoginsOf(document).ShouldBeEmpty();
        AnswersOf(document).ShouldBe(["200", "500"]);
    }

    [Fact]
    public async Task AnOperationWithAPolicyThatLetsEveryoneInHasTheLoginToo()
    {
        // Arrange
        await using var app = await StartAsync(new Case(static app => app.MapGet("/orders", static () => 1).RequireAuthorization(static policy => policy.RequireAssertion(static _ => true))));

        // Act
        var (statusCode, document) = await ReadAsync(app);

        // Assert
        statusCode.ShouldBe(HttpStatusCode.OK);
        LoginsOf(document).ShouldBe(["bearer"]);
        AnswersOf(document).ShouldBe(["200", "401", "403", "500"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnActionWithARouteInEachGroupHasTheStrictestRules(bool openGroupFirst)
    {
        // Arrange
        await using var app = await StartAsync(new Case(
            app =>
            {
                if (openGroupFirst)
                {
                    app.MapGroup("/open").MapControllers();
                }

                app.MapGroup("/admin").RequireAuthorization(_adminPolicy).MapControllers();
                app.MapGroup("/closed").RequireAuthorization().MapControllers();
                if (!openGroupFirst)
                {
                    app.MapGroup("/open").MapControllers();
                }
            },
            static services => AddController<BareController>(services)));

        // Act
        var (_, document) = await ReadAsync(app);

        // Assert
        LoginsOf(document).ShouldBe(["bearer"]);
        AnswersOf(document).ShouldBe(["200", "401", "403", "500"], ignoreOrder: true);
    }

    [Fact]
    public async Task WithoutAuthorizationServicesOnlyAnOperationThatAsksForALoginHasIt()
    {
        // Arrange
        var builder = CreateBuilder();
        await using var app = builder.Build();
        app.MapGet("/orders", static () => 1);
        app.MapGet("/closed-orders", [Authorize] static () => 1);
        app.MapGet("/admin-orders", [Authorize(AdminPolicy)] static () => 1);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        // Act
        var (statusCode, document) = await ReadAsync(app);

        // Assert
        statusCode.ShouldBe(HttpStatusCode.OK);
        LoginsOf(document).ShouldBeEmpty();
        AnswersOf(document).ShouldBe(["200", "500"]);
        LoginsOf(document, "/closed-orders").ShouldBe(["bearer"]);
        AnswersOf(document, "/closed-orders").ShouldBe(["200", "401", "500"], ignoreOrder: true);
        LoginsOf(document, "/admin-orders").ShouldBe(["bearer"]);
        AnswersOf(document, "/admin-orders").ShouldBe(["200", "401", "403", "500"], ignoreOrder: true);
    }

    [Fact]
    public async Task APolicyThatDoesNotExistKeepsTheDocumentAndIsLogged()
    {
        // Arrange
        await using var app = await StartAsync(new Case(static app =>
        {
            app.MapGet("/orders", static () => 1);
            app.MapGet("/closed-orders", [Authorize("Shopp")] static () => 1);
        }));

        // Act
        var (_, document) = await ReadAsync(app);

        // Assert
        LoginsOf(document).ShouldBeEmpty();
        LoginsOf(document, "/closed-orders").ShouldBe(["bearer"]);
        AnswersOf(document, "/closed-orders").ShouldBe(["200", "401", "403", "500"], ignoreOrder: true);
        var warning = _warnings.ShouldHaveSingleItem();
        warning.ShouldContain("GET closed-orders");
        warning.ShouldContain("'Shopp'");
    }

    [Fact]
    public async Task APolicyProviderThatFailsKeepsTheDocument()
    {
        // Arrange
        await using var app = await StartAsync(new Case(
            static app =>
            {
                app.MapGet("/orders", static () => 1);
                app.MapGet("/closed-orders", [Authorize] static () => 1);
            },
            static services => services.AddSingleton<IAuthorizationPolicyProvider, FailingPolicyProvider>()));
        var documents = app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(DependencyInjection.DefaultDocumentName);

        // Act
        var document = await documents.GetOpenApiDocumentAsync(CancellationToken);

        // Assert
        document.Paths["/orders"].Operations![HttpMethod.Get].Responses!.Keys.ShouldBe(["200", "500"]);
        document.Paths["/closed-orders"].Operations![HttpMethod.Get].Responses!.Keys.ShouldBe(["200", "401", "403", "500"], ignoreOrder: true);
        _warnings.ShouldContain(static warning => warning.Contains("No login server", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOperationKeepsTheAnswersThatItDescribesItself()
    {
        // Arrange
        await using var app = await StartAsync(new Case(static app =>
        {
            app.MapGet("/errors", static () => TypedResults.Ok(1)).ProducesErrors(ErrorType.Unauthorized, ErrorType.Forbidden).RequireAuthorization(_adminPolicy);
            app.MapGet("/own-body", static () => TypedResults.Ok(1)).Produces<Refusal>(StatusCodes.Status401Unauthorized).RequireAuthorization();
            app.MapGet("/no-body", static () => TypedResults.Ok(1)).Produces(StatusCodes.Status401Unauthorized).RequireAuthorization();
            app.MapGet("/typed-result", static Results<Ok<int>, UnauthorizedHttpResult> () => TypedResults.Ok(1)).RequireAuthorization();
            app.MapGet("/orders", static () => 1).Produces(StatusCodes.Status401Unauthorized);
        }));

        // Act
        var document = await ReadDocumentAsync(app);

        // Assert
        ProblemOf(document, "401", "/errors").ShouldBe("#/components/schemas/ProblemDetails");
        ProblemOf(document, "403", "/errors").ShouldBe("#/components/schemas/ProblemDetails");
        ((string?)ResponsesOf(document, "/errors")["401"]!["description"]).ShouldBe("Unauthorized");
        var ownBody = ResponsesOf(document, "/own-body")["401"]!["content"]!.AsObject().ShouldHaveSingleItem();
        ownBody.Key.ShouldBe("application/json");
        ((string?)ownBody.Value!["schema"]!["$ref"]).ShouldEndWith("Refusal");
        ProblemOf(document, "401", "/no-body").ShouldBe("#/components/schemas/ProblemDetails");
        ((string?)ResponsesOf(document, "/no-body")["401"]!["description"]).ShouldBe("Unauthorized");
        ProblemOf(document, "401", "/typed-result").ShouldBe("#/components/schemas/ProblemDetails");
        ResponsesOf(document, "/orders")["401"]!.AsObject().ContainsKey("content").ShouldBeFalse();
    }

    private static string[] LoginsOf(JsonNode document, string path = "/orders") =>
        [.. (document["paths"]![path]!["get"]!["security"]?.AsArray() ?? []).Select(static login => login!.AsObject().ShouldHaveSingleItem().Key)];

    private static JsonObject ResponsesOf(JsonNode document, string path = "/orders") =>
        document["paths"]![path]!["get"]!["responses"]!.AsObject();

    private static string[] AnswersOf(JsonNode document, string path = "/orders") =>
        [.. ResponsesOf(document, path).Select(static response => response.Key)];

    private static string? ProblemOf(JsonNode document, string statusCode, string path = "/orders") =>
        (string?)ResponsesOf(document, path)[statusCode]?["content"]!.AsObject().ShouldHaveSingleItem().Value!["schema"]!["$ref"];

    private static void AddFallbackPolicy(IServiceCollection services) =>
        services.Configure<AuthorizationOptions>(static options => options.FallbackPolicy = _policy);

    private static IMvcBuilder AddController<TController>(IServiceCollection services) =>
        services.AddControllers().ConfigureApplicationPartManager(static parts =>
        {
            parts.FeatureProviders.Clear();
            parts.FeatureProviders.Add(new OneController(typeof(TController)));
        });

    private WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ILoggerProvider>(_ => new WarningLog(_warnings));
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, static options =>
            options.AddSecurityScheme("bearer", static _ => new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" }));

        return builder;
    }

    private async Task<WebApplication> StartAsync(Case value)
    {
        var builder = CreateBuilder();
        builder.Services.AddAuthentication().AddBearerToken();
        builder.Services.AddAuthorizationBuilder().AddPolicy(Policy, _policy).AddPolicy(AdminPolicy, _adminPolicy);
        value.Configure?.Invoke(builder.Services);

        var app = builder.Build();
        value.Map(app);
        app.MapPost("/login", static () => TypedResults.SignIn(new ClaimsPrincipal(new ClaimsIdentity("test")), authenticationScheme: BearerTokenDefaults.AuthenticationScheme)).AllowAnonymous();
        app.MapOpenApiEndpoints().AllowAnonymous();
        await app.StartAsync(CancellationToken);

        return app;
    }

    private static async Task<(HttpStatusCode StatusCode, JsonNode Document)> ReadAsync(WebApplication app, bool withLogin = false)
    {
        using var client = app.GetTestClient();
        if (withLogin)
        {
            using var login = await client.PostAsync(new Uri("/login", UriKind.Relative), null, CancellationToken);
            var token = JsonNode.Parse(await login.Content.ReadAsStringAsync(CancellationToken))!["accessToken"];
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string?)token);
        }

        using var answer = await client.GetAsync(new Uri("/orders", UriKind.Relative), CancellationToken);

        return (answer.StatusCode, await ReadDocumentAsync(app));
    }

    private static async Task<JsonNode> ReadDocumentAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!;
    }

    private sealed record Case(Action<WebApplication> Map, Action<IServiceCollection>? Configure = null);

    private sealed record Refusal(string Reason);

    private sealed class OwnRequirement : IAuthorizationRequirement;

    private sealed class WarningLog(ConcurrentQueue<string> warnings) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                warnings.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class RequiresLoginAttribute : Attribute, IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new DenyAnonymousAuthorizationRequirement()];
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    private sealed class RequiresAdminAttribute : AuthorizeAttribute, IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new RolesAuthorizationRequirement(["admin"])];
    }

    private sealed class ClosedPolicyProvider : IAuthorizationPolicyProvider
    {
        public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName) => Task.FromResult<AuthorizationPolicy?>(null);

        public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => Task.FromResult(_policy);

        public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => Task.FromResult<AuthorizationPolicy?>(_policy);
    }

    private sealed class FailingPolicyProvider : IAuthorizationPolicyProvider
    {
        public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName) => throw new InvalidOperationException("No login server");

        public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => throw new InvalidOperationException("No login server");

        public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => throw new InvalidOperationException("No login server");
    }

    private sealed class OneController(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(System.Reflection.IntrospectionExtensions.GetTypeInfo(controller));
    }

    [ApiController]
    private sealed class BareController : ControllerBase
    {
        [HttpGet("/orders")]
        public ActionResult<int> Get() => Ok(1);
    }

    [ApiController]
    [Authorize]
    private sealed class ClosedController : ControllerBase
    {
        [HttpGet("/orders")]
        public ActionResult<int> Get() => Ok(1);
    }

    [ApiController]
    [Authorize(Policy)]
    private sealed class PolicyController : ControllerBase
    {
        [HttpGet("/orders")]
        public ActionResult<int> Get() => Ok(1);
    }

    [ApiController]
    private sealed class ClosedActionController : ControllerBase
    {
        [Authorize]
        [HttpGet("/orders")]
        public ActionResult<int> Get() => Ok(1);
    }

    [ApiController]
    [Authorize]
    private sealed class OpenActionController : ControllerBase
    {
        [AllowAnonymous]
        [HttpGet("/orders")]
        public ActionResult<int> Get() => Ok(1);
    }

    [ApiController]
    [RequiresLogin]
    private sealed class RequirementController : ControllerBase
    {
        [HttpGet("/orders")]
        public ActionResult<int> Get() => Ok(1);
    }
}
