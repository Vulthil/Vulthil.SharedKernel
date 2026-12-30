using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the facts of a property: whether it can be null, its default value, and whether it is obsolete. The schema of its
/// type does not have these facts, because other properties use that schema too.
/// </summary>
public sealed class PropertyFactsOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(PropertyFactsOpenApiDocumentTests);

    public static TheoryData<Delegate> EndpointsWithADefaultValue => new(
        static Painted () => null!,
        static () => new Outcome<int, PaintWrong>(1).ToIResult());

    [Theory]
    [InlineData("code")]
    [InlineData("price")]
    [InlineData("size")]
    [InlineData("color")]
    [InlineData("codes")]
    public async Task APropertyWithoutASetterIsNotNullableWhenItsTypeIsNot(string name)
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static ReadOnly () => null!));

        // Assert
        AllowsNull(schemas[Prefix + "ReadOnly"]!["properties"]![name]!).ShouldBeFalse();
    }

    [Theory]
    [InlineData("otherCode")]
    [InlineData("otherPrice")]
    [InlineData("otherSize")]
    [InlineData("otherColor")]
    [InlineData("otherCodes")]
    public async Task APropertyWithoutASetterIsNullableWhenItsTypeIs(string name)
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static ReadOnly () => null!));

        // Assert
        AllowsNull(schemas[Prefix + "ReadOnly"]!["properties"]![name]!).ShouldBeTrue();
    }

    [Fact]
    public async Task AFieldIsNullableWhenItsTypeIs()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static WithFields () => null!));

        // Assert
        var properties = schemas[Prefix + "WithFields"]!["properties"]!;
        AllowsNull(properties["price"]!).ShouldBeFalse();
        AllowsNull(properties["otherPrice"]!).ShouldBeTrue();
    }

    [Fact]
    public async Task ThePlainValueOfAnErrorRecordHasACodeAndADescription()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static () => new Outcome<int, GridWrong>(1).ToIResult()));

        // Assert
        var properties = schemas[Prefix + "GridWrong"]!["properties"]!;
        ((string?)properties["code"]!["type"]).ShouldBe("string");
        ((string?)properties["description"]!["type"]).ShouldBe("string");
    }

#if !NET11_0_OR_GREATER
    [Fact]
    public async Task ATextThatAConstructorSetsCanBeNullInARequestWhenItsParameterCan()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Labeled () => null!));

        // Assert
        AllowsNull(schemas[Prefix + "Labeled"]!["properties"]!["label"]!).ShouldBeTrue();
    }

    [Fact]
    public async Task AValueOfAnyTypeWithoutASetterHasNoChoice()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Payload () => null!));

        // Assert
        ((string?)schemas[Prefix + "Payload"]!["properties"]!["body"]!["$ref"]).ShouldBe("#/components/schemas/JsonElement");
    }
#endif

    [Theory]
    [MemberData(nameof(EndpointsWithADefaultValue))]
    public async Task TheDefaultValueOfAPropertyIsNotInTheSchemaOfItsType(Delegate endpoint)
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(endpoint));

        // Assert
        schemas[Prefix + "Color"]!.AsObject().ContainsKey("default").ShouldBeFalse();
        schemas[Prefix + "Size"]!.AsObject().ContainsKey("default").ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(EndpointsWithADefaultValue))]
    public async Task EachPropertyHasItsOwnDefaultValue(Delegate endpoint)
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(endpoint);

        // Assert
        var properties = NodesIn(document).OfType<JsonObject>().Single(static members => members.ContainsKey("topcoat"));
        ((string?)properties["color"]!["default"]).ShouldBe("Red");
        ((string?)properties["topcoat"]!["default"]).ShouldBe("Blue");
        ((int?)properties["size"]!["default"]).ShouldBe(1);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task AnObsoletePropertyDoesNotMakeItsTypeObsolete()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Changed () => null!));

        // Assert
        schemas[Prefix + "Money"]!.AsObject().ContainsKey("deprecated").ShouldBeFalse();
        ((bool?)schemas[Prefix + "Changed"]!["properties"]!["oldPrice"]!["deprecated"]).ShouldBe(true);
        schemas[Prefix + "Changed"]!["properties"]!["price"]!.AsObject().ContainsKey("deprecated").ShouldBeFalse();
    }

    [Fact]
    public async Task AnObsoletePropertyOfAnErrorRecordIsObsolete()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static () => new Outcome<int, ChangeWrong>(1).ToIResult()));

        // Assert
        schemas[Prefix + "Money"]!.AsObject().ContainsKey("deprecated").ShouldBeFalse();
        ((bool?)schemas["ChangeWrongData"]!["allOf"]![1]!["properties"]!["oldPrice"]!["deprecated"]).ShouldBe(true);
    }
#endif

    private static async Task<JsonObject> ReadDocumentAsync(Delegate endpoint)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();

        await using var app = builder.Build();
        app.MapGet("/values", endpoint);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!.AsObject();
    }

    private static JsonObject SchemasOf(JsonObject document) => document["components"]!["schemas"]!.AsObject();

    private static bool AllowsNull(JsonNode schema) =>
        schema["oneOf"]?.AsArray().Any(static choice => AllowsNull(choice!)) ?? TypesOf(schema).Contains("null");

    private static string?[] TypesOf(JsonNode schema) =>
        schema["type"] is JsonArray types ? [.. types.Select(static type => (string?)type)] : [(string?)schema["type"]];

    private static IEnumerable<JsonNode> NodesIn(JsonNode node)
    {
        var children = node switch
        {
            JsonObject members => members.Select(static member => member.Value),
            JsonArray items => items,
            _ => [],
        };

        return children.OfType<JsonNode>().SelectMany(NodesIn).Prepend(node);
    }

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

    public readonly record struct Money(decimal Amount);

    public sealed class ReadOnly
    {
        public string Code { get; } = string.Empty;

        public string? OtherCode { get; }

        public Money Price { get; }

        public Money? OtherPrice { get; }

        public Size Size { get; }

        public Size? OtherSize { get; }

        public Color Color { get; }

        public Color? OtherColor { get; }

        public IReadOnlyList<string> Codes { get; } = [];

        public IReadOnlyList<string>? OtherCodes { get; }
    }

    public sealed class Labeled(string? label)
    {
        public string Label { get; } = label ?? string.Empty;
    }

    internal sealed class WithFields
    {
        [JsonInclude]
        public Money Price;

        [JsonInclude]
        public Money? OtherPrice;
    }

    public sealed class Payload
    {
        public JsonElement? Body { get; }
    }

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record GridWrong(GridWrong? Parent, int Row) : Error("Grid.Wrong", "The grid is wrong.");

    public sealed record Painted(Color Color = Color.Red, Color Topcoat = Color.Blue, Size Size = Size.Large);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record PaintWrong(Color Color = Color.Red, Color Topcoat = Color.Blue, Size Size = Size.Large) : Error("Paint.Wrong", "The paint is wrong.");

#pragma warning disable S1133 // The tests need an obsolete property, so it stays.
    public sealed record Changed([property: Obsolete("Use Price.")] Money OldPrice, Money Price);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record ChangeWrong([property: Obsolete("Use Price.")] Money OldPrice, Money Price) : Error("Change.Wrong", "The change is wrong.");
#pragma warning restore S1133
}
