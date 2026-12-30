#if NET11_0_OR_GREATER
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the schemas of the types inside a C# union. Each type has the same schema as in an answer without a union.
/// </summary>
public sealed class UnionTypesOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(UnionTypesOpenApiDocumentTests);

    public static TheoryData<Delegate> EndpointsWithAUnion => new(
        static Price () => new Refusal("Sold out", 1),
        static Price? () => null,
        static () => new List<Price>(),
        static () => new List<Price?>(),
        static () => new Dictionary<string, Price>(),
        static () => new Basket(new Refusal("Sold out", 1), null, [], null),
        static Prices () => new List<Price>(),
        static Answer () => new Price(new Refusal("Sold out", 1)),
        static () => new Outcome<Price, PriceUnknown>(new Price(new Refusal("Sold out", 1))).ToIResult(),
        static () => new Outcome<int, PriceWrong>(1).ToIResult());

    [Theory]
    [MemberData(nameof(EndpointsWithAUnion))]
    public async Task ATypeInAUnionHasTheSchemaThatAnAnswerWithoutAUnionGivesIt(Delegate endpoint)
    {
        // Arrange
        var expected = SchemasOf(await ReadDocumentAsync(AnswerWithoutAUnion));

        // Act
        var schemas = SchemasOf(await ReadDocumentAsync(endpoint));

        // Assert
        foreach (var name in new[] { "Money", "Refusal", "Color", "Size" })
        {
            schemas[Prefix + name].ShouldNotBeNull(name).ToJsonString().ShouldBe(expected[Prefix + name]!.ToJsonString());
        }
    }

    [Theory]
    [MemberData(nameof(EndpointsWithAUnion))]
    public async Task TheOrderOfTheEndpointsDoesNotChangeTheSchemas(Delegate endpoint)
    {
        // Arrange & Act
        var unionFirst = await ReadDocumentAsync(endpoint, AnswerWithoutAUnion);
        var unionLast = await ReadDocumentAsync(AnswerWithoutAUnion, endpoint);

        // Assert
        SchemasOf(unionFirst).ToJsonString().ShouldBe(SchemasOf(unionLast).ToJsonString());
    }

    [Fact]
    public async Task TheMembersOfAStructInAUnionHaveTheirTypes()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Price () => new Refusal("Sold out", 1)));

        // Assert
        var properties = schemas[Prefix + "Money"]!["properties"]!;
        ((string?)properties["amount"]!["format"]).ShouldBe("decimal");
        NullableReferenceIn(properties["otherColor"]!).ShouldBe("Color");
        NullableReferenceIn(properties["fees"]!["items"]!).ShouldBe("Fee");
        ((string?)schemas[Prefix + "Color"]!["type"]).ShouldBe("string");
        schemas[Prefix + "Color"]!["enum"]!.AsArray().Select(static value => (string?)value).ShouldBe(["Red", "Blue"]);
        ((string?)schemas[Prefix + "Fee"]!["properties"]!["percentage"]!["format"]).ShouldBe("decimal");
    }

    [Fact]
    public async Task AClassInAUnionHasTheTypesOfItsMembers()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Price () => new Refusal("Sold out", 1)));

        // Assert
        ((string?)schemas[Prefix + "Refusal"]!["properties"]!["limit"]!["format"]).ShouldBe("decimal");
    }

    [Fact]
    public async Task ACaseWithoutASchemaOfItsOwnHasItsType()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Quantity () => 1m));

        // Assert
        var cases = schemas[Prefix + "Quantity"]!["anyOf"]!;
        ((string?)cases[0]!["format"]).ShouldBe("decimal");
        ((string?)cases[1]!["additionalProperties"]!["format"]).ShouldBe("decimal");
        NullableReferenceIn(cases[2]!["items"]!["items"]!).ShouldBe("Fee");
    }

    [Fact]
    public async Task ACollectionThatATypeInAUnionHasTwiceIsDescribedEachTime()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Choice () => new Rows(null, [], [])));

        // Assert
        var properties = schemas[Prefix + "Rows"]!["properties"]!;
        ((string?)properties["second"]!["items"]!["items"]!["format"]).ShouldBe("decimal");
        properties["second"]!.ToJsonString().ShouldBe(properties["first"]!.ToJsonString());
    }

    [Fact]
    public async Task ACollectionThatIsACaseTooIsDescribedInAList()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Shelf? () => null));

        // Assert
        var properties = schemas[Prefix + "Shelf"]!["properties"]!;
        ((string?)properties["second"]!["items"]!["type"]).ShouldBe("array");
        properties["second"]!.ToJsonString().ShouldBe(properties["first"]!.ToJsonString());
    }

    [Fact]
    public async Task ATypeWithCasesInAUnionIsTheBaseOfItsCases()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Choice () => new Rows(null, [], [])));

        // Assert
        var card = schemas[Prefix + "PayCard"]!["allOf"]!;
        ((string?)card[0]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Pay");
        ((string?)card[1]!["properties"]!["fee"]!["format"]).ShouldBe("decimal");
    }

    [Fact]
    public async Task AProblemInAUnionHasTheErrorMembers()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Reply () => new ProblemDetails()));

        // Assert
        var properties = schemas[nameof(ProblemDetails)]!["properties"]!.AsObject();
        properties.ContainsKey("errors").ShouldBeTrue();
        properties.ContainsKey("errorCodes").ShouldBeTrue();
    }

    private static Details AnswerWithoutAUnion() => new(new Money(1, Color.Red, null, Size.Small, []), new Refusal("Sold out", 1));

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

    private static string? NullableReferenceIn(JsonNode schema)
    {
        var choices = schema["oneOf"].ShouldNotBeNull().AsArray();
        choices.Count.ShouldBe(2);
        ((string?)choices[0]!["type"]).ShouldBe("null");

        return ((string?)choices[1]!["$ref"])?.Replace($"#/components/schemas/{Prefix}", string.Empty, StringComparison.Ordinal);
    }

    [JsonConverter(typeof(JsonStringEnumConverter<Color>))]
    internal enum Color
    {
        Red,
        Blue,
    }

    internal enum Size
    {
        Small,
        Large,
    }

    internal readonly record struct Fee(decimal Percentage);

    internal readonly record struct Money(decimal Amount, Color Color, Color? OtherColor, Size Size, IReadOnlyList<Fee?> Fees);

    internal sealed record Refusal(string Reason, decimal Limit);

    internal sealed record Details(Money Money, Refusal Refusal);

    internal union Price(Money, Refusal);

    internal sealed record Basket(Price Total, Price? Discount, IReadOnlyList<Price> Items, IReadOnlyDictionary<string, Price?>? Others);

    internal union Prices(List<Price>, Dictionary<string, Price>);

    internal union Answer(Price, Reply);

    internal union Reply(Fee, ProblemDetails);

    internal union Quantity(decimal, Dictionary<string, decimal>, List<List<Fee?>>);

    internal sealed record Rows(Rows? Parent, IReadOnlyList<IReadOnlyList<decimal>> First, IReadOnlyList<IReadOnlyList<decimal>> Second);

    internal sealed record Shelf(
        Labels Labels,
        Shelf? Parent,
        IReadOnlyList<IReadOnlyList<Fee>> First,
        IReadOnlyList<IReadOnlyList<Fee>> Second);

    internal union Labels(IReadOnlyList<Fee>, IReadOnlyList<Refusal>);

    internal union Choice(Rows, Pay);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Card), "card")]
    internal abstract record Pay
    {
        internal sealed record Card(decimal Fee) : Pay;
    }

    [PublicError]
    [ErrorType(ErrorType.NotFound)]
    internal sealed record PriceUnknown(int Number) : Error("Price.Unknown", "The price is unknown.");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    internal sealed record PriceWrong(Price Price) : Error("Price.Wrong", "The price is wrong.");
}
#endif
