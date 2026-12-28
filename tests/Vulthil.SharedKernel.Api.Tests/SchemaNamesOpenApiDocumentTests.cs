using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the names of the component schemas in a generated OpenAPI document. A schema is found by its name only, so two
/// types with one name would describe one of them with the properties of the other.
/// </summary>
public sealed class SchemaNamesOpenApiDocumentTests : BaseUnitTestCase
{
    [Fact]
    public async Task NestedTypesWithTheSameNameGetTheirOwnSchemas()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host =>
        {
            host.MapPost("/orders", (PlaceOrder.Request request) => new PlaceOrder.Response(request.Lines));
            host.MapPost("/payments", (ReceivePayment.Request request) => new ReceivePayment.Response(request.Paid));
        });

        // Assert
        PropertiesOf(document, RequestSchema(document, "/orders")).ShouldBe(["lines"]);
        PropertiesOf(document, ResponseSchema(document, "/orders")).ShouldBe(["count"]);
        PropertiesOf(document, RequestSchema(document, "/payments")).ShouldBe(["orderId", "paid"]);
        PropertiesOf(document, ResponseSchema(document, "/payments")).ShouldBe(["receipt"]);
    }

    [Fact]
    public async Task TypesWithTheSameNameInTwoNamespacesGetTheirOwnSchemas()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host =>
        {
            host.MapPost("/orders", () => new SameNames.Orders.Address("Main Street"));
            host.MapPost("/customers", () => new SameNames.Customers.Address("a@example.com"));
        });

        // Assert
        PropertiesOf(document, ResponseSchema(document, "/orders")).ShouldBe(["street"]);
        PropertiesOf(document, ResponseSchema(document, "/customers")).ShouldBe(["email"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATypeWithTheNameOfAnErrorSchemaGetsItsOwnSchema(bool mapTypesFirst)
    {
        // Arrange
        Action<WebApplication> mapErrors = static host => host.MapPost("/errors", () => new Outcome<int, ParcelError>(1).ToIResult());
        Action<WebApplication> mapTypes = static host =>
        {
            host.MapPost("/base", () => new SameNames.ErrorData(1));
            host.MapPost("/record", () => new SameNames.LostData(1));
        };

        // Act
        var document = await ReadDocumentAsync(mapTypesFirst ? mapTypes + mapErrors : mapErrors + mapTypes);

        // Assert
        PropertiesOf(document, ResponseSchema(document, "/base")).ShouldBe(["line"]);
        PropertiesOf(document, ResponseSchema(document, "/record")).ShouldBe(["bytes"]);
        var error = document["paths"]!["/errors"]!["post"]!["responses"]!["404"]!["content"]!["application/problem+json"]!["schema"]!["allOf"]![1]!;
        var lost = SchemaOf(document, error["properties"]!["errorData"]!["oneOf"]![0]!)["allOf"]!.AsArray();
        PropertiesOf(document, lost[0]!).ShouldBe(["$type"]);
        lost[1]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["$type", "parcelId"]);
    }

    [Fact]
    public async Task TheDiscriminatorOfANestedTypeFindsTheDerivedSchemas()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host =>
        {
            host.MapPost("/pets", static Pets.Animal () => new Pets.Cat("Tom"));
            host.MapPost("/cattle", static Cattle.Animal () => new Cattle.Cat(4));
        });

        // Assert
        OwnPropertiesOf(document, DerivedSchema(document, "/pets", "cat")).ShouldBe(["name"]);
        OwnPropertiesOf(document, DerivedSchema(document, "/cattle", "cat")).ShouldBe(["mice"]);
    }

    [Fact]
    public async Task ACaseThatIsNestedInItsPolymorphicTypeHasTheNameOfThatTypeOnce()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host =>
        {
            host.MapPost("/delivery", static Delivery () => new Delivery.Failed("Nobody at home"));
            host.MapPost("/refund", static Refund () => new Refund.Failed(3));
        });

        // Assert
        NameOf(DerivedSchema(document, "/delivery", "failed")).ShouldBe($"{nameof(SchemaNamesOpenApiDocumentTests)}DeliveryFailed");
        OwnPropertiesOf(document, DerivedSchema(document, "/delivery", "failed")).ShouldBe(["reason"]);
        OwnPropertiesOf(document, DerivedSchema(document, "/refund", "failed")).ShouldBe(["attempts"]);
    }

    [Fact]
    public async Task TheCallerCanReplaceTheNames()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(
            host => host.MapPost("/orders", (PlaceOrder.Request request) => new PlaceOrder.Response(request.Lines)),
            options => options.CreateSchemaReferenceId = static typeInfo =>
                OpenApiOptions.CreateDefaultSchemaReferenceId(typeInfo) is { } name ? $"My{name}" : null);

        // Assert
        NameOf(RequestSchema(document, "/orders")).ShouldBe("MyRequest");
        NameOf(ResponseSchema(document, "/orders")).ShouldBe("MyResponse");
    }

    private static async Task<JsonObject> ReadDocumentAsync(Action<WebApplication> mapEndpoints, Action<OpenApiOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, configure ?? (static _ => { }));

        await using var app = builder.Build();
        mapEndpoints(app);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!.AsObject();
    }

    private static JsonNode RequestSchema(JsonObject document, string path) =>
        document["paths"]![path]!["post"]!["requestBody"]!["content"]!["application/json"]!["schema"]!;

    private static JsonNode ResponseSchema(JsonObject document, string path) =>
        document["paths"]![path]!["post"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"]!;

    private static JsonObject DerivedSchema(JsonObject document, string path, string discriminator) => new()
    {
        ["$ref"] = (string?)SchemaOf(document, ResponseSchema(document, path))["discriminator"]!["mapping"]![discriminator],
    };

    private static string NameOf(JsonNode schema) =>
        ((string?)schema["$ref"])?.Split('/')[^1] ?? throw new JsonException($"The schema is not a reference: {schema}");

    private static JsonNode SchemaOf(JsonObject document, JsonNode schema) => document["components"]!["schemas"]![NameOf(schema)]!;

    private static string[] PropertiesOf(JsonObject document, JsonNode schema) =>
        [.. SchemaOf(document, schema)["properties"]!.AsObject().Select(static property => property.Key)];

    private static string[] OwnPropertiesOf(JsonObject document, JsonNode derivedSchema) =>
        [.. SchemaOf(document, derivedSchema)["allOf"]![1]!["properties"]!.AsObject().Select(static property => property.Key)];

    public static class PlaceOrder
    {
        public sealed record Request(int Lines);

        public sealed record Response(int Count);
    }

    public static class ReceivePayment
    {
        public sealed record Request(Guid OrderId, decimal Paid);

        public sealed record Response(decimal Receipt);
    }

    public abstract record ParcelError(string Code, string Description) : Error(Code, Description);

    [PublicError]
    [ErrorType(ErrorType.NotFound)]
    public sealed record Lost(string ParcelId) : ParcelError("Parcel.Lost", $"Parcel {ParcelId} is lost.");

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Failed), "failed")]
    public abstract record Delivery
    {
        public sealed record Failed(string Reason) : Delivery;
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Failed), "failed")]
    public abstract record Refund
    {
        public sealed record Failed(int Attempts) : Refund;
    }

    public static class Pets
    {
        [JsonPolymorphic]
        [JsonDerivedType(typeof(Cat), "cat")]
        public abstract record Animal;

        public sealed record Cat(string Name) : Animal;
    }

    public static class Cattle
    {
        [JsonPolymorphic]
        [JsonDerivedType(typeof(Cat), "cat")]
        public abstract record Animal;

        public sealed record Cat(int Mice) : Animal;
    }
}
