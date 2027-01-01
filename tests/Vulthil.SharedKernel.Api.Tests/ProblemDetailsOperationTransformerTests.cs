using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Vulthil.xUnit;
using Microsoft.OpenApi;
#if NET11_0_OR_GREATER
using ContentMediaType = Microsoft.OpenApi.IOpenApiMediaType;
#else
using ContentMediaType = Microsoft.OpenApi.OpenApiMediaType;
#endif

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class ProblemDetailsOperationTransformerTests : BaseUnitTestCase
{
    private const string ProblemJsonMediaType = "application/problem+json";

    private readonly Lazy<ProblemDetailsOperationTransformer> _lazyTarget;
    private ProblemDetailsOperationTransformer Target => _lazyTarget.Value;

    public ProblemDetailsOperationTransformerTests()
    {
        Use(new OpenApiOptions());
        _lazyTarget = new(CreateInstance<ProblemDetailsOperationTransformer>);
    }

    [Fact]
    public async Task TransformAsyncAddsMissing500ResponseWithProblemJsonSchema()
    {
        // Arrange
        var operation = new OpenApiOperation();

        // Act
        await Target.TransformAsync(operation, CreateContext(), CancellationToken);

        // Assert
        var response = operation.Responses!["500"];
        Assert.False(string.IsNullOrEmpty(response.Description));
        var mediaType = response.Content![ProblemJsonMediaType];
        Assert.NotNull(mediaType.Schema);
    }

    [Fact]
    public async Task TransformAsyncMergesExisting500ResponseWithoutContentPreservingDescription()
    {
        // Arrange
        var operation = new OpenApiOperation
        {
            Responses = new OpenApiResponses
            {
                ["500"] = new OpenApiResponse { Description = "Custom description", Content = null }
            }
        };

        // Act
        await Target.TransformAsync(operation, CreateContext(), CancellationToken);

        // Assert
        var response = operation.Responses["500"];
        Assert.Equal("Custom description", response.Description);
        var mediaType = response.Content![ProblemJsonMediaType];
        Assert.NotNull(mediaType.Schema);
    }

    [Fact]
    public async Task TransformAsyncMergesExisting500ResponseWithContentPreservingDescriptionAndExistingMediaTypes()
    {
        // Arrange
        var existingContent = new Dictionary<string, ContentMediaType>(StringComparer.Ordinal)
        {
            ["application/json"] = new OpenApiMediaType()
        };
        var operation = new OpenApiOperation
        {
            Responses = new OpenApiResponses
            {
                ["500"] = new OpenApiResponse { Description = "Custom description", Content = existingContent }
            }
        };

        // Act
        await Target.TransformAsync(operation, CreateContext(), CancellationToken);

        // Assert
        var response = operation.Responses["500"];
        Assert.Equal("Custom description", response.Description);
        Assert.True(response.Content!.ContainsKey("application/json"));
        var mediaType = response.Content[ProblemJsonMediaType];
        Assert.NotNull(mediaType.Schema);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task TransformAsyncKeepsExistingProblemJsonMediaTypeReference()
    {
        // Arrange
        var reference = new OpenApiMediaTypeReference("ProblemJson", null, null);
        var operation = new OpenApiOperation
        {
            Responses = new OpenApiResponses
            {
                ["500"] = new OpenApiResponse
                {
                    Description = "Custom description",
                    Content = new Dictionary<string, ContentMediaType>(StringComparer.Ordinal) { [ProblemJsonMediaType] = reference },
                }
            }
        };

        // Act
        await Target.TransformAsync(operation, CreateContext(), CancellationToken);

        // Assert
        Assert.Same(reference, operation.Responses["500"].Content![ProblemJsonMediaType]);
    }
#endif

    [Fact]
    public async Task TransformAsyncRefersToTheProblemDetailsComponent()
    {
        // Arrange
        var operation = new OpenApiOperation();
        var context = CreateContext();

        // Act
        await Target.TransformAsync(operation, context, CancellationToken);

        // Assert
        var reference = Assert.IsType<OpenApiSchemaReference>(operation.Responses!["500"].Content![ProblemJsonMediaType].Schema);
        Assert.Equal("ProblemDetails", reference.Reference.Id);
        var schema = context.Document!.Components!.Schemas!["ProblemDetails"];
        Assert.Equal(JsonSchemaType.Object, schema.Type);
        Assert.Contains("detail", schema.Properties!.Keys);
        Assert.Contains("status", schema.Properties.Keys);
    }

    [Fact]
    public async Task TransformAsyncThrowsOnNullOperation()
    {
        // Arrange

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await Target.TransformAsync(null!, CreateContext(), CancellationToken));
    }

    private static OpenApiOperationTransformerContext CreateContext() => new()
    {
        DocumentName = "v1",
        Description = new ApiDescription { ActionDescriptor = new ActionDescriptor() },
        Document = new OpenApiDocument(),
        ApplicationServices = new ServiceCollection().AddOpenApiServices().BuildServiceProvider(),
    };
}
