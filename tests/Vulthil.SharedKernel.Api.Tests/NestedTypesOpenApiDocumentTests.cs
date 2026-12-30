using System.Collections.Immutable;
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
/// Pins that a type has its complete schema in each place: inside a type that comes a second time, inside a base class
/// that is not abstract, and inside a case.
/// </summary>
public sealed class NestedTypesOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(NestedTypesOpenApiDocumentTests);

    public static TheoryData<Delegate> EndpointsWithACategoryInside => new(
        static Order () => null!,
        static Line? () => null,
        static () => new List<Order>(),
        static () => new Dictionary<string, Line>(),
        static Shipment? () => null,
        static Parcel () => null!,
        static IStock () => null!,
        static Booking () => null!,
        static Person () => null!,
        static () => new Outcome<int, OrderWrong>(1).ToIResult(),
        static () => new Outcome<int, ParcelWrong>(1).ToIResult());

    [Theory]
    [MemberData(nameof(EndpointsWithACategoryInside))]
    public async Task ATypeHasTheSameSchemaInEachPlace(Delegate endpoint)
    {
        // Arrange
        var expected = SchemasOf(await ReadDocumentAsync(static () => new Category("Books", 1, null, Color.Red)));

        // Act
        var schemas = SchemasOf(await ReadDocumentAsync(endpoint));

        // Assert
        foreach (var name in new[] { "Category", "Money", "Color" })
        {
            schemas[Prefix + name].ShouldNotBeNull(name).ToJsonString().ShouldBe(expected[Prefix + name]!.ToJsonString());
        }
    }

    [Theory]
    [MemberData(nameof(EndpointsWithACategoryInside))]
    public async Task NoSchemaAllowsAnyValue(Delegate endpoint)
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(endpoint);

        // Assert
        NodesIn(document).ShouldAllBe(static node => !(node is JsonObject && node.AsObject().Count == 0));
    }

    [Theory]
    [MemberData(nameof(EndpointsWithACategoryInside))]
    public async Task EveryReferenceHasAComponent(Delegate endpoint)
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(endpoint);

        // Assert
        var names = SchemasOf(document).Select(static schema => $"#/components/schemas/{schema.Key}").ToHashSet(StringComparer.Ordinal);
        NodesIn(document).OfType<JsonValue>()
            .Where(static value => value.TryGetValue<string>(out var text) && text.StartsWith("#/components/schemas/", StringComparison.Ordinal))
            .ShouldAllBe(value => names.Contains((string)value!));
    }

    [Theory]
    [MemberData(nameof(EndpointsWithACategoryInside))]
    public async Task TheOrderOfTheEndpointsDoesNotChangeTheSchemas(Delegate endpoint)
    {
        // Arrange
        var category = static () => new Category("Books", 1, null, Color.Red);

        // Act
        var categoryFirst = SchemasOf(await ReadDocumentAsync(category, endpoint));
        var categoryLast = SchemasOf(await ReadDocumentAsync(endpoint, category));

        // Assert
        categoryFirst.ToJsonString().ShouldBe(categoryLast.ToJsonString());
    }

    [Fact]
    public async Task ABaseClassThatIsNotAbstractHasTheTypesOfItsMembers()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Parcel () => null!));

        // Assert
        var properties = schemas[Prefix + "ParcelBase"]!["properties"]!;
        ((string?)properties["weight"]!["format"]).ShouldBe("decimal");
        ((string?)properties["fees"]!["items"]!["oneOf"]![0]!["type"]).ShouldBe("null");
        ((string?)properties["fees"]!["items"]!["oneOf"]![1]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
        properties["otherSizes"]!.ToJsonString().ShouldBe(properties["sizes"]!.ToJsonString());
        ((string?)properties["otherSizes"]!["items"]!["items"]!["format"]).ShouldBe("decimal");
    }

    [Fact]
    public async Task TheItemsOfACaseThatIsAListHaveTheirType()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static IStock () => null!));

        // Assert
        var items = schemas[$"{Prefix}IStock{Prefix}FeeCollection"]!["allOf"]![1]!["properties"]!["$values"]!["items"]!;
        ((string?)items["oneOf"]![0]!["type"]).ShouldBe("null");
        ((string?)items["oneOf"]![1]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
    }

    [Fact]
    public async Task ABaseWithoutItsCasesDoesNotReferToThem()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Person () => null!));

        // Assert
        schemas[Prefix + "Contact"]!.AsObject().ContainsKey("discriminator").ShouldBeFalse();
    }

    [Fact]
    public async Task AnItemInANullableListStructIsNullableWhenItsTypeIs()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Table () => null!));

        // Assert
        var properties = schemas[Prefix + "Table"]!["properties"]!;
        TypesOf(properties["rows"]!["items"]!).ShouldBe(["null", "array"]);
        TypesOf(properties["rows"]!["items"]!["items"]!).ShouldBe(["integer", "string"]);
        TypesOf(properties["cells"]!["items"]!).ShouldBe(["array"]);
        TypesOf(properties["cells"]!["items"]!["items"]!).ShouldBe(["null", "integer", "string"]);
    }

    [Fact]
    public async Task AListInANullableListStructThatACaseHasTwiceKeepsItsDepth()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Panel () => null!));

        // Assert
        var properties = schemas[Prefix + "PanelGrid"]!["allOf"]![1]!["properties"]!;
        properties["second"]!["items"]!.ToJsonString().ShouldBe(properties["first"]!["items"]!.ToJsonString());
        ((string?)properties["second"]!["items"]!["items"]!["type"]).ShouldBe("string");
    }

    private static async Task<JsonObject> ReadDocumentAsync(params Delegate[] endpoints)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();

        await using var app = builder.Build();
        foreach (var (index, endpoint) in endpoints.Index())
        {
            app.MapGet($"/{index}", endpoint);
        }

        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!.AsObject();
    }

    private static JsonObject SchemasOf(JsonObject document) => document["components"]!["schemas"]!.AsObject();

    private static string[] TypesOf(JsonNode schema) =>
        schema["type"] is JsonArray types ? [.. types.Select(static type => (string)type!)] : [(string)schema["type"]!];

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

    public readonly record struct Money(decimal Amount);

    public sealed record Category(string Name, decimal Discount, Money? Fee, Color Color);

    public sealed record Product(Category Category);

    public sealed record Line(Line? Next, Order Order, Product Product);

    public sealed record Order(Line? First, IReadOnlyList<Product> Products);

    public readonly record struct Shipment(Order Order, IReadOnlyList<Line> Lines);

    [JsonDerivedType(typeof(Letter), "letter")]
    public record Parcel(
        decimal Weight,
        Product Product,
        IReadOnlyList<Money?> Fees,
        IReadOnlyList<IReadOnlyList<decimal>> Sizes,
        IReadOnlyList<IReadOnlyList<decimal>> OtherSizes)
    {
        public sealed record Letter(decimal Weight, Product Product, IReadOnlyList<Money?> Fees, IReadOnlyList<IReadOnlyList<decimal>> Sizes, IReadOnlyList<IReadOnlyList<decimal>> OtherSizes, string Stamp)
            : Parcel(Weight, Product, Fees, Sizes, OtherSizes);
    }

    [JsonDerivedType(typeof(FeeCollection), "fees")]
    [JsonDerivedType(typeof(Shelf), "shelf")]
    public interface IStock;

    public sealed class FeeCollection : List<Money?>, IStock;

    public sealed record Shelf(Product Product, Order Order) : IStock;

    [JsonDerivedType(typeof(Card), "card")]
    public record Payment
    {
        public sealed record Card(Product Product, Money Amount) : Payment;
    }

    public sealed record Booking(Payment Payment, Payment.Card Card, Product Product, Money Amount);

    [JsonDerivedType(typeof(Unknown))]
    [JsonDerivedType(typeof(Member), "member")]
    public abstract record Contact
    {
        public sealed record Unknown : Contact;

        public sealed record Member(Product Product, Money Fee) : Contact;
    }

    public sealed record Person(Contact Contact, Contact.Member Member, Product Product, Money Fee);

    public sealed record Table(ImmutableArray<ImmutableArray<int>?>? Rows, ImmutableArray<ImmutableArray<int?>>? Cells);

    [JsonDerivedType(typeof(Grid), "grid")]
    public abstract record Panel
    {
        public sealed record Grid(ImmutableArray<IReadOnlyList<string>> First, ImmutableArray<IReadOnlyList<string>>? Second) : Panel;
    }

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record OrderWrong(Order Order, Line Line) : Error("Order.Wrong", "The order is wrong.");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record ParcelWrong(Parcel Parcel) : Error("Parcel.Wrong", "The parcel is wrong.");
}
