using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the parts of a generated OpenAPI document that a client generator needs to choose the right type: the type of an
/// enum that is sent as text, the format of a <see cref="decimal"/>, and the base type of a JSON polymorphic type.
/// </summary>
public sealed class ClientTypesOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(ClientTypesOpenApiDocumentTests);

    [Fact]
    public async Task AnEnumThatIsSentAsTextIsAString()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/order", () => new Order(Color.Red, Color.Blue, Size.Small)));

        // Assert
        TypesOf(schemas[Prefix + "Color"]!).ShouldBe(["string"]);
        schemas[Prefix + "Color"]!["enum"]!.AsArray().Select(static value => (string?)value).ShouldBe(["Red", "Blue"]);
    }

    [Fact]
    public async Task AnEnumThatIsSentAsANumberStaysAnInteger()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/order", () => new Order(Color.Red, Color.Blue, Size.Small)));

        // Assert
        TypesOf(schemas[Prefix + "Size"]!).ShouldBe(["integer"]);
    }

    [Fact]
    public async Task ADecimalHasTheDecimalFormat()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/price", () => new Price(1, 2, 3)));

        // Assert
        var properties = schemas[Prefix + "Price"]!["properties"]!;
        ((string?)properties["amount"]!["format"]).ShouldBe("decimal");
        ((string?)properties["discount"]!["format"]).ShouldBe("decimal");
        ((string?)properties["weight"]!["format"]).ShouldBe("double");
    }

    [Fact]
    public async Task ACaseOfAPolymorphicTypeInheritsFromTheSchemaOfThatType()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/delivery", static Delivery () => new Delivery.Failed("Nobody at home")));

        // Assert
        var delivery = schemas[Prefix + "Delivery"]!.AsObject();
        delivery.ContainsKey("anyOf").ShouldBeFalse();
        TypesOf(delivery["properties"]!["$type"]!).ShouldBe(["string"]);
        RequiredOf(delivery).ShouldBe(["$type"]);
        delivery["discriminator"]!["mapping"]!.AsObject()
            .Select(static mapping => (mapping.Key, (string?)mapping.Value))
            .ShouldBe([("failed", $"#/components/schemas/{Prefix}DeliveryFailed"), ("arrived", $"#/components/schemas/{Prefix}DeliveryArrived")]);

        var failed = schemas[Prefix + "DeliveryFailed"]!["allOf"]!.AsArray();
        ((string?)failed[0]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Delivery");
        failed[1]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["reason"]);
        RequiredOf(failed[1]!).ShouldBe(["reason"]);
    }

    [Fact]
    public async Task ACaseWithoutPropertiesInheritsToo()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/delivery", static Delivery () => new Delivery.Arrived()));

        // Assert
        var arrived = schemas[Prefix + "DeliveryArrived"]!["allOf"]!.AsArray();
        ((string?)arrived[0]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Delivery");
        arrived.Count.ShouldBe(2);
        TypesOf(arrived[1]!).ShouldBe(["object"]);
    }

    [Fact]
    public async Task ATypeThatIsUsedOnItsOwnTooStaysAPlainSchema()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host =>
        {
            host.MapPost("/delivery", static Delivery () => new Delivery.Failed("Nobody at home"));
            host.MapPost("/failed", () => new Delivery.Failed("Nobody at home"));
        });

        // Assert
        schemas["Failed"]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["reason"]);
    }

    [Fact]
    public async Task APolymorphicTypeWithoutADiscriminatorStaysAChoice()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/shape", static Shape () => new Shape.Circle(1)));

        // Assert
        schemas[Prefix + "Shape"]!["anyOf"]!.AsArray().Count.ShouldBe(1);
    }

    [Fact]
    public async Task ACaseThatAllowsNoOtherPropertiesStaysInTheChoice()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(
            host => host.MapPost("/delivery", static Delivery () => new Delivery.Failed("Nobody at home")),
            options => options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);

        // Assert
        schemas[Prefix + "Delivery"]!["anyOf"]!.AsArray().Count.ShouldBe(2);
        schemas[Prefix + "DeliveryFailed"]!.AsObject().ContainsKey("allOf").ShouldBeFalse();
    }

    private static async Task<JsonObject> ReadSchemasAsync(Action<WebApplication> mapEndpoints, Action<JsonSerializerOptions>? configureJson = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();
        builder.Services.Configure<JsonOptions>(options => configureJson?.Invoke(options.SerializerOptions));

        await using var app = builder.Build();
        mapEndpoints(app);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!["components"]!["schemas"]!.AsObject();
    }

    private static string?[] TypesOf(JsonNode schema) => schema["type"] switch
    {
        JsonArray types => [.. types.Select(static type => (string?)type)],
        { } type => [(string?)type],
        null => [],
    };

    private static string?[] RequiredOf(JsonNode schema) => [.. schema["required"]!.AsArray().Select(static name => (string?)name)];

    [JsonConverter(typeof(JsonStringEnumConverter<Color>))]
    public enum Color
    {
        Red,
        Blue,
    }

    public enum Size
    {
        Small,
        Large,
    }

    public sealed record Order(Color Color, Color? OtherColor, Size Size);

    public sealed record Price(decimal Amount, decimal? Discount, double Weight);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Failed), "failed")]
    [JsonDerivedType(typeof(Arrived), "arrived")]
    public abstract record Delivery
    {
        public sealed record Failed(string Reason) : Delivery;

        public sealed record Arrived : Delivery;
    }

    [JsonDerivedType(typeof(Circle))]
    public abstract record Shape
    {
        public sealed record Circle(int Radius) : Shape;
    }
}
