#if NET11_0_OR_GREATER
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
/// Pins the null of a C# union with a case that can be null. The null belongs to the union, and not to the schema of the
/// type in the case, because other places use that schema too.
/// </summary>
public sealed class NullableUnionsOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(NullableUnionsOpenApiDocumentTests);

    public static TheoryData<Delegate, string> UnionsThatCanBeNull => new()
    {
        { static MaybeMoney () => new Refusal("Sold out"), nameof(MaybeMoney) },
        { static MaybeColor () => new Refusal("Sold out"), nameof(MaybeColor) },
        { static MaybeRefusal () => new Money(1), nameof(MaybeRefusal) },
        { static MaybeText () => new Refusal("Sold out"), nameof(MaybeText) },
        { static MaybeTexts () => "a", nameof(MaybeTexts) },
        { static MaybeMoneys () => new Money(1), nameof(MaybeMoneys) },
        { static MaybeColors () => Color.Red, nameof(MaybeColors) },
        { static MaybePrice () => "a", nameof(MaybePrice) },
        { static MaybeList () => new Refusal("Sold out"), nameof(MaybeList) },
        { static () => new List<MaybeMoney>(), nameof(MaybeMoney) },
        { static () => new Basket(new Refusal("Sold out"), null, [], new Money(1), Color.Red), nameof(MaybeColor) },
        { static () => new Outcome<int, BasketWrong>(1).ToIResult(), nameof(MaybeMoney) },
    };

    [Theory]
    [MemberData(nameof(UnionsThatCanBeNull))]
    public async Task AUnionWithACaseThatCanBeNullAllowsNull(Delegate endpoint, string name)
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(endpoint));

        // Assert
        AllowsNull(schemas[Prefix + name]!, schemas).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(UnionsThatCanBeNull))]
    public async Task TheTypesInTheCasesDoNotAllowNull(Delegate endpoint, string name)
    {
        // Arrange
        var expected = SchemasOf(await ReadDocumentAsync(static () => new Details(new Money(1), new Refusal("Sold out"), Color.Red, "a")));

        // Act
        var schemas = SchemasOf(await ReadDocumentAsync(endpoint));

        // Assert
        name.ShouldNotBeNull();
        var types = schemas.Where(schema => expected.ContainsKey(schema.Key)).ToArray();
        types.ShouldNotBeEmpty();
        types.ShouldAllBe(schema => JsonNode.DeepEquals(schema.Value, expected[schema.Key]));
    }

    [Fact]
    public async Task ANullCaseIsNullInTheJson()
    {
        // Arrange
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        MaybeMoney union = (Money?)null;

        // Act
        var json = JsonSerializer.Serialize(union, options);

        // Assert
        json.ShouldBe("null");
        JsonSerializer.Deserialize<MaybeMoney>(json, options).Value.ShouldBeNull();
    }

    [Fact]
    public async Task AUnionWithoutANullableCaseDoesNotAllowNull()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Price () => new Money(1)));

        // Assert
        AllowsNull(schemas[Prefix + "Price"]!, schemas).ShouldBeFalse();
    }

    [Fact]
    public async Task ANullableUnionAllowsNullInEachPlace()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(static () => new Basket(new Refusal("Sold out"), null, [], new Money(1), Color.Red));

        // Assert
        var schemas = SchemasOf(document);
        var properties = schemas[Prefix + "Basket"]!["properties"]!;
        AllowsNull(properties["total"]!, schemas).ShouldBeTrue();
        AllowsNull(properties["discount"]!, schemas).ShouldBeTrue();
        AllowsNull(properties["items"]!["items"]!, schemas).ShouldBeTrue();
        AllowsNull(properties["price"]!, schemas).ShouldBeFalse();
    }

    [Fact]
    public async Task AnAnswerThatCanBeANullableUnionAllowsNull()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(static MaybeMoney? () => null);

        // Assert
        var answer = document["paths"]!["/values"]!["get"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"]!;
        AllowsNull(answer, SchemasOf(document)).ShouldBeTrue();
    }

    [Fact]
    public async Task ACaseThatTheSchemaOfItsUnionLeavesWithoutATypeHasItsType()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Lists () => new List<Refusal>()));

        // Assert
        ((string?)schemas[Prefix + "Names"]!["type"]).ShouldBe("array");
    }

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

    private static bool AllowsNull(JsonNode schema, JsonObject schemas)
    {
        if ((string?)schema["$ref"] is { } reference)
        {
            return AllowsNull(schemas[reference.Split('/')[^1]]!, schemas);
        }

        var typeAllowsNull = schema["type"] switch
        {
            JsonArray types => types.Any(static type => (string?)type == "null"),
            { } type => (string?)type == "null",
            null => true,
        };

        return typeAllowsNull
            && schema["enum"]?.AsArray().Contains(null) != false
            && schema["anyOf"]?.AsArray().Any(choice => AllowsNull(choice!, schemas)) != false
            && (schema["oneOf"] is not JsonArray choices || choices.Count(choice => AllowsNull(choice!, schemas)) == 1);
    }

    [JsonConverter(typeof(JsonStringEnumConverter<Color>))]
    internal enum Color
    {
        Red,
        Blue,
    }

    internal readonly record struct Money(decimal Amount);

    internal sealed record Refusal(string Reason);

    internal sealed record Details(Money Money, Refusal Refusal, Color Color, Price Price);

    internal union Price(Money, string);

    internal union MaybeMoney(Money?, Refusal);

    internal union MaybeColor(Color?, Refusal);

    internal union MaybeRefusal(Money, Refusal?);

    internal union MaybeText(string?, Refusal);

    internal union MaybeTexts(string?, Uri?);

    internal union MaybeMoneys(Money?, Refusal?);

    internal union MaybeColors(Color?, Money?);

    internal union MaybePrice(Price?, string);

    internal union MaybeList(IReadOnlyList<Money>?, Refusal);

    internal union Lists(IReadOnlyList<Refusal>, Names);

    internal union Names(IReadOnlyList<string>, string[]);

    internal sealed record Basket(MaybeMoney Total, MaybeMoney? Discount, IReadOnlyList<MaybeMoney?> Items, Price Price, MaybeColor Color);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    internal sealed record BasketWrong(MaybeMoney? Total) : Error("Basket.Wrong", "The basket is wrong.");
}
#endif
