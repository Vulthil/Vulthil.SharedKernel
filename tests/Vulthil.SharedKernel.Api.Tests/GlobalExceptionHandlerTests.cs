using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.SharedKernel.Exceptions;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class GlobalExceptionHandlerTests : BaseUnitTestCase
{
    private readonly Lazy<GlobalExceptionHandler> _lazyTarget;
    private GlobalExceptionHandler Target => _lazyTarget.Value;

    public GlobalExceptionHandlerTests()
    {
        _lazyTarget = new(CreateInstance<GlobalExceptionHandler>);
    }

    [Fact]
    public async Task TryHandleAsyncWritesFiveHundredProblemDetailsWithoutLeakingTheExceptionMessage()
    {
        // Arrange
        ProblemDetailsContext? capturedContext = null;
        GetMock<IProblemDetailsService>()
            .Setup(service => service.TryWriteAsync(It.IsAny<ProblemDetailsContext>()))
            .Callback<ProblemDetailsContext>(context => capturedContext = context)
            .ReturnsAsync(true);
        var httpContext = new DefaultHttpContext();
        var exception = new InvalidOperationException("sensitive internal detail");

        // Act
        var handled = await Target.TryHandleAsync(httpContext, exception, CancellationToken);

        // Assert
        Assert.True(handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, httpContext.Response.StatusCode);
        Assert.NotNull(capturedContext);
        Assert.Same(exception, capturedContext.Exception);
        Assert.Same(httpContext, capturedContext.HttpContext);
        Assert.Equal("An unexpected error occurred", capturedContext.ProblemDetails.Title);
        Assert.Equal(StatusCodes.Status500InternalServerError, capturedContext.ProblemDetails.Status);
        Assert.Null(capturedContext.ProblemDetails.Detail);
    }

    [Fact]
    public async Task TryHandleAsyncAnswersAnExceptionThatCarriesAnErrorWithTheProblemItsErrorMapsTo()
    {
        // Arrange
        ProblemDetailsContext? capturedContext = null;
        GetMock<IProblemDetailsService>()
            .Setup(service => service.TryWriteAsync(It.IsAny<ProblemDetailsContext>()))
            .Callback<ProblemDetailsContext>(context => capturedContext = context)
            .ReturnsAsync(true);
        var httpContext = new DefaultHttpContext();
        var exception = new OrderLockedException();

        // Act
        var handled = await Target.TryHandleAsync(httpContext, exception, CancellationToken);

        // Assert
        Assert.True(handled);
        Assert.Equal(StatusCodes.Status409Conflict, httpContext.Response.StatusCode);
        Assert.NotNull(capturedContext);
        Assert.Same(exception, capturedContext.Exception);
        Assert.Equal(StatusCodes.Status409Conflict, capturedContext.ProblemDetails.Status);
        Assert.Equal(OrderLockedException.Locked.Description, capturedContext.ProblemDetails.Detail);
        Assert.Contains(OrderLockedException.Locked.Code, capturedContext.ProblemDetails.Extensions.Keys);
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status413PayloadTooLarge)]
    [InlineData(StatusCodes.Status415UnsupportedMediaType)]
    [InlineData(StatusCodes.Status503ServiceUnavailable)]
    public async Task TryHandleAsyncAnswersABadHttpRequestExceptionWithItsOwnStatusCodeWithoutLeakingItsMessage(int statusCode)
    {
        // Arrange
        ProblemDetailsContext? capturedContext = null;
        GetMock<IProblemDetailsService>()
            .Setup(service => service.TryWriteAsync(It.IsAny<ProblemDetailsContext>()))
            .Callback<ProblemDetailsContext>(context => capturedContext = context)
            .ReturnsAsync(true);
        var httpContext = new DefaultHttpContext();
        var exception = new BadHttpRequestException("sensitive internal detail", statusCode);

        // Act
        var handled = await Target.TryHandleAsync(httpContext, exception, CancellationToken);

        // Assert
        Assert.True(handled);
        Assert.Equal(statusCode, httpContext.Response.StatusCode);
        Assert.NotNull(capturedContext);
        Assert.Same(exception, capturedContext.Exception);
        Assert.Equal(statusCode, capturedContext.ProblemDetails.Status);
        Assert.DoesNotContain(exception.Message, JsonSerializer.Serialize(capturedContext.ProblemDetails), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, LogLevel.Warning)]
    [InlineData(StatusCodes.Status413PayloadTooLarge, LogLevel.Warning)]
    [InlineData(StatusCodes.Status503ServiceUnavailable, LogLevel.Error)]
    public async Task TryHandleAsyncLogsABadHttpRequestExceptionAtTheLevelOfItsStatusCode(int statusCode, LogLevel expectedLevel)
    {
        // Arrange
        var exception = new BadHttpRequestException("The request is wrong.", statusCode);

        // Act
        await Target.TryHandleAsync(new DefaultHttpContext(), exception, CancellationToken);

        // Assert
        var logged = Assert.Single(GetMock<ILogger<GlobalExceptionHandler>>().Invocations, invocation => invocation.Method.Name == nameof(ILogger.Log));
        Assert.Equal(expectedLevel, logged.Arguments[0]);
        Assert.Same(exception, logged.Arguments[3]);
    }

    [Fact]
    public async Task TryHandleAsyncLogsTheFailedPathWithoutLineBreaks()
    {
        // Arrange
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/error-page";
        httpContext.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature { Path = "/orders/7\r\nforged\u2028line" });

        // Act
        await Target.TryHandleAsync(httpContext, new OrderLockedException(), CancellationToken);

        // Assert
        var logged = Assert.Single(GetMock<ILogger<GlobalExceptionHandler>>().Invocations, invocation => invocation.Method.Name == nameof(ILogger.Log));
        Assert.Equal("Exception while processing GET /orders/7forgedline answered with 409", logged.Arguments[2]?.ToString());
    }

    [Fact]
    public async Task TryHandleAsyncAnswersABadHttpRequestExceptionThatCarriesAnErrorWithTheProblemItsErrorMapsTo()
    {
        // Arrange
        GetMock<IProblemDetailsService>()
            .Setup(service => service.TryWriteAsync(It.IsAny<ProblemDetailsContext>()))
            .ReturnsAsync(true);
        var httpContext = new DefaultHttpContext();

        // Act
        await Target.TryHandleAsync(httpContext, new OrderHeaderMissingException(), CancellationToken);

        // Assert
        Assert.Equal(StatusCodes.Status404NotFound, httpContext.Response.StatusCode);
    }

    public static TheoryData<Exception, int> ExceptionsWithTheirStatusCode => new()
    {
        { new OrderNotFoundException(), StatusCodes.Status404NotFound },
        { new BadHttpRequestException("The order was not found.", StatusCodes.Status404NotFound), StatusCodes.Status404NotFound },
        { new OrderLockedException(), StatusCodes.Status409Conflict },
        { new InvalidOperationException(), StatusCodes.Status500InternalServerError },
    };

    [Theory]
    [MemberData(nameof(ExceptionsWithTheirStatusCode))]
    public async Task TryHandleAsyncSetsTheStatusCodeAndReturnsFalseWhenTheProblemDetailsServiceCannotWriteTheResponse(Exception exception, int expectedStatus)
    {
        // Arrange
        GetMock<IProblemDetailsService>()
            .Setup(service => service.TryWriteAsync(It.IsAny<ProblemDetailsContext>()))
            .ReturnsAsync(false);
        var httpContext = new DefaultHttpContext();

        // Act
        var handled = await Target.TryHandleAsync(httpContext, exception, CancellationToken);

        // Assert
        Assert.False(handled);
        Assert.Equal(expectedStatus, httpContext.Response.StatusCode);
    }

    [Fact]
    public async Task TryHandleAsyncThrowsOnNullHttpContext()
    {
        // Arrange

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await Target.TryHandleAsync(null!, new InvalidOperationException(), CancellationToken));
    }

    public sealed class OrderLockedException() : DomainException(Locked)
    {
        public static Error Locked { get; } = Error.Conflict("Order.Locked", "Order 7 is locked.");
    }

    public sealed class OrderNotFoundException() : DomainException(Error.NotFound("Order.NotFound", "Order 7 was not found."));

    public sealed class OrderHeaderMissingException() : BadHttpRequestException("The request has no order header."), IHasError
    {
        public Error Error { get; } = Error.NotFound("Order.NotFound", "The order was not found.");
    }
}
