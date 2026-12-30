using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class ProblemDetailsExtensionsTests : BaseUnitTestCase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddProblemDetailsHandlingComposesConsumerCustomizationRegardlessOfRegistrationOrder(bool consumerRegistersFirst)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        var consumerCalled = false;
        void ConsumerCustomization(ProblemDetailsContext context) => consumerCalled = true;

        if (consumerRegistersFirst)
        {
            services.Configure<ProblemDetailsOptions>(options => options.CustomizeProblemDetails = ConsumerCustomization);
            services.AddProblemDetailsHandling();
        }
        else
        {
            services.AddProblemDetailsHandling();
            services.Configure<ProblemDetailsOptions>(options => options.CustomizeProblemDetails = ConsumerCustomization);
        }

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ProblemDetailsOptions>>().Value;
        var problemDetails = new ProblemDetails();
        var context = new ProblemDetailsContext
        {
            HttpContext = new DefaultHttpContext(),
            ProblemDetails = problemDetails
        };

        // Act
        options.CustomizeProblemDetails!.Invoke(context);

        // Assert
        Assert.True(consumerCalled);
        Assert.True(problemDetails.Extensions.ContainsKey("requestId"));
    }

    [Fact]
    public void AddProblemDetailsHandlingKeepsTheExceptionHandlerOptionsOfTheApp()
    {
        // Arrange
        var services = new ServiceCollection();
        services.Configure<ExceptionHandlerOptions>(options => options.ExceptionHandlingPath = "/error");
        services.AddProblemDetailsHandling();
        services.Configure<ExceptionHandlerOptions>(options => options.AllowStatusCode404Response = false);
        using var provider = services.BuildServiceProvider();

        // Act
        var options = provider.GetRequiredService<IOptions<ExceptionHandlerOptions>>().Value;

        // Assert
        Assert.Equal("/error", options.ExceptionHandlingPath.Value);
        Assert.False(options.AllowStatusCode404Response);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddProblemDetailsHandlingKeepsTheSuppressDiagnosticsCallbackOfTheAppRegardlessOfRegistrationOrder(bool appConfiguresFirst)
    {
        // Arrange
        var services = new ServiceCollection();
        static bool AppCallback(ExceptionHandlerSuppressDiagnosticsContext context) => false;
        Func<ExceptionHandlerSuppressDiagnosticsContext, bool> appCallback = AppCallback;

        if (appConfiguresFirst)
        {
            services.Configure<ExceptionHandlerOptions>(options => options.SuppressDiagnosticsCallback = appCallback);
            services.AddProblemDetailsHandling();
        }
        else
        {
            services.AddProblemDetailsHandling();
            services.Configure<ExceptionHandlerOptions>(options => options.SuppressDiagnosticsCallback = appCallback);
        }

        using var provider = services.BuildServiceProvider();

        // Act
        var options = provider.GetRequiredService<IOptions<ExceptionHandlerOptions>>().Value;

        // Assert
        Assert.Same(appCallback, options.SuppressDiagnosticsCallback);
    }

    public static TheoryData<ExceptionHandledType> EveryHandledType => new(Enum.GetValues<ExceptionHandledType>());

    public static MatrixTheoryData<ExceptionHandledType, int> EveryHandledTypeWithAServerErrorAndAClientErrorStatus => new(
        Enum.GetValues<ExceptionHandledType>(),
        [StatusCodes.Status500InternalServerError, StatusCodes.Status404NotFound]);

    [Theory]
    [MemberData(nameof(EveryHandledType))]
    public void TheMiddlewareDiagnosticsOfAClientErrorAreSuppressedHoweverItWasAnswered(ExceptionHandledType handledBy)
    {
        // Act
        var suppressed = SuppressesDiagnostics(new BadHttpRequestException("The request is malformed."), StatusCodes.Status400BadRequest, handledBy);

        // Assert
        Assert.True(suppressed);
    }

    [Theory]
    [MemberData(nameof(EveryHandledTypeWithAServerErrorAndAClientErrorStatus))]
    public void TheMiddlewareDiagnosticsOfAServerErrorAreSuppressedOnlyWhenAnExceptionHandlerAnsweredIt(ExceptionHandledType handledBy, int responseStatus)
    {
        // Act
        var suppressed = SuppressesDiagnostics(new InvalidOperationException(), responseStatus, handledBy);

        // Assert
        Assert.Equal(handledBy == ExceptionHandledType.ExceptionHandlerService, suppressed);
    }

    [Theory]
    [MemberData(nameof(EveryHandledType))]
    public void TheMiddlewareDiagnosticsOfAClientErrorAnsweredWithAServerErrorAreSuppressedOnlyWhenAnExceptionHandlerAnsweredIt(ExceptionHandledType handledBy)
    {
        // Act
        var suppressed = SuppressesDiagnostics(new BadHttpRequestException("The request is malformed."), StatusCodes.Status500InternalServerError, handledBy);

        // Assert
        Assert.Equal(handledBy == ExceptionHandledType.ExceptionHandlerService, suppressed);
    }

    [Fact]
    public void AddProblemDetailsHandlingThrowsOnNullServices()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => ProblemDetailsExtensions.AddProblemDetailsHandling(null!));
    }

    [Fact]
    public void UseProblemDetailsHandlingRegistersMiddlewareAndReturnsTheApplicationBuilder()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddProblemDetailsHandling();
        using var app = builder.Build();

        // Act
        var result = app.UseProblemDetailsHandling();

        // Assert
        Assert.Same(app, result);
    }

    [Fact]
    public void UseProblemDetailsHandlingThrowsOnNullApp()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => ProblemDetailsExtensions.UseProblemDetailsHandling(null!));
    }

    [Fact]
    public void ComposedCustomizationSetsInstanceFromRequestMethodAndPathWhenNotAlreadySet()
    {
        // Arrange
        var customize = CreateComposedCustomization();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/widgets/1";
        var problemDetails = new ProblemDetails();
        var context = new ProblemDetailsContext { HttpContext = httpContext, ProblemDetails = problemDetails };

        // Act
        customize.Invoke(context);

        // Assert
        Assert.Equal("GET /widgets/1", problemDetails.Instance);
    }

    [Fact]
    public void ComposedCustomizationPreservesAnAlreadySetInstanceOnAnErrorPage()
    {
        // Arrange
        var customize = CreateComposedCustomization();
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature { Path = "/widgets/1" });
        var problemDetails = new ProblemDetails { Instance = "custom-instance" };
        var context = new ProblemDetailsContext { HttpContext = httpContext, ProblemDetails = problemDetails };

        // Act
        customize.Invoke(context);

        // Assert
        Assert.Equal("custom-instance", problemDetails.Instance);
    }

    [Fact]
    public void ComposedCustomizationPreservesAnAlreadySetInstance()
    {
        // Arrange
        var customize = CreateComposedCustomization();
        var problemDetails = new ProblemDetails { Instance = "custom-instance" };
        var context = new ProblemDetailsContext { HttpContext = new DefaultHttpContext(), ProblemDetails = problemDetails };

        // Act
        customize.Invoke(context);

        // Assert
        Assert.Equal("custom-instance", problemDetails.Instance);
    }

    [Fact]
    public void ComposedCustomizationDoesNotAddTraceIdExtensionWhenNoActivityIsCurrent()
    {
        // Arrange
        var previousActivity = Activity.Current;
        Activity.Current = null;
        try
        {
            var customize = CreateComposedCustomization();
            var problemDetails = new ProblemDetails();
            var context = new ProblemDetailsContext { HttpContext = new DefaultHttpContext(), ProblemDetails = problemDetails };

            // Act
            customize.Invoke(context);

            // Assert
            Assert.False(problemDetails.Extensions.ContainsKey("traceId"));
        }
        finally
        {
            Activity.Current = previousActivity;
        }
    }

    [Fact]
    public void ComposedCustomizationAddsTraceIdExtensionWhenAnActivityIsCurrent()
    {
        // Arrange
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        using var activitySource = new ActivitySource(nameof(ComposedCustomizationAddsTraceIdExtensionWhenAnActivityIsCurrent));
        using var activity = activitySource.StartActivity("test-activity");
        Assert.NotNull(activity);
        var customize = CreateComposedCustomization();
        var problemDetails = new ProblemDetails();
        var context = new ProblemDetailsContext { HttpContext = new DefaultHttpContext(), ProblemDetails = problemDetails };

        // Act
        customize.Invoke(context);

        // Assert
        Assert.Equal(activity.Id, problemDetails.Extensions["traceId"]);
    }

    private static bool SuppressesDiagnostics(Exception exception, int responseStatus, ExceptionHandledType handledBy)
    {
        var services = new ServiceCollection();
        services.AddProblemDetailsHandling();
        using var provider = services.BuildServiceProvider();
        var callback = provider.GetRequiredService<IOptions<ExceptionHandlerOptions>>().Value.SuppressDiagnosticsCallback;
        Assert.NotNull(callback);

        var httpContext = new DefaultHttpContext();
        httpContext.Response.StatusCode = responseStatus;

        return callback(new ExceptionHandlerSuppressDiagnosticsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ExceptionHandledBy = handledBy,
        });
    }

    private static Action<ProblemDetailsContext> CreateComposedCustomization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddProblemDetailsHandling();
        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IOptions<ProblemDetailsOptions>>().Value.CustomizeProblemDetails!;
    }
}
