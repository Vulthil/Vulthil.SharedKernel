using System.Collections;
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the schemas of a list or a dictionary that a type has twice. The JSON schema describes the second one with a
/// pointer to the first one, and a pointer that is not followed leaves a schema that allows any value.
/// </summary>
public sealed class RepeatedCollectionsOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(RepeatedCollectionsOpenApiDocumentTests);

    public static TheoryData<Delegate> TypesWithTheSameCollectionTwice => new(
        static () => new Twice<List<List<int>>>(null, [], []),
        static () => new Twice<List<List<List<int>>>>(null, [], []),
        static () => new Twice<List<List<decimal?>>>(null, [], []),
        static () => new Twice<List<List<Color>>>(null, [], []),
        static () => new Twice<List<List<Color?>>>(null, [], []),
        static () => new Twice<List<List<Cell>>>(null, [], []),
        static () => new Twice<List<List<Money?>>>(null, [], []),
        static () => new Twice<List<List<Node>>>(null, [], []),
        static () => new Twice<List<ImmutableArray<int>?>>(null, [], []),
        static () => new Twice<Dictionary<string, Dictionary<string, decimal>>>(null, [], []),
        static () => new Twice<Dictionary<string, List<int>>>(null, [], []),
        static () => new Twice<List<Dictionary<string, Cell>>>(null, [], []),
        static () => new Outer(new Twice<IReadOnlyList<IReadOnlyList<int>>>(null, [], []), []),
        static () => new Sheet(null, null, [], []),
        static () => new List<Twice<List<List<int>>>>(),
        static Grid () => new Grid.Rows(null, [], []),
        static () => new Outcome<int, GridWrong>(1).ToIResult(),
        static () => new Outcome<int, OuterWrong>(1).ToIResult());

    [Theory]
    [MemberData(nameof(TypesWithTheSameCollectionTwice))]
    public async Task TheSecondCollectionHasTheSchemaOfTheFirst(Delegate endpoint)
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(endpoint);

        // Assert
        var types = NodesIn(document).OfType<JsonObject>().Where(static members => members.ContainsKey("first")).ToArray();
        types.ShouldNotBeEmpty();
        types.ShouldAllBe(static properties => JsonNode.DeepEquals(properties["second"], properties["first"]));
        NodesIn(document).ShouldAllBe(static node => !(node is JsonObject && node.AsObject().Count == 0));
    }

    [Fact]
    public async Task TheItemsOfTheSecondCollectionHaveTheirTypes()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Numbers? () => null));

        // Assert
        var properties = schemas[Prefix + "Numbers"]!["properties"]!;
        ((string?)properties["otherRows"]!["items"]!["type"]).ShouldBe("array");
        ((string?)properties["otherRows"]!["items"]!["items"]!["format"]).ShouldBe("int32");
        ((string?)properties["otherPrices"]!["additionalProperties"]!["type"]).ShouldBe("object");
        ((string?)properties["otherPrices"]!["additionalProperties"]!["additionalProperties"]!["format"]).ShouldBe("decimal");
    }

    [Fact]
    public async Task TheItemsOfTheSecondCollectionReferToTheirType()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static () => new Twice<List<List<Money?>>>(null, [], [])));

        // Assert
        var items = schemas.Single(static schema => schema.Key.Contains(nameof(Twice<>), StringComparison.Ordinal)).Value!["properties"]!["second"]!["items"]!["items"]!;
        var choices = items["oneOf"].ShouldNotBeNull().AsArray();
        ((string?)choices[0]!["type"]).ShouldBe("null");
        ((string?)choices[1]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
    }

    [Fact]
    public async Task ACaseThatIsAListStaysAnObjectWithAListOfValues()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static () => new Family(new Numbered(), [], [])));

        // Assert
        var numbered = schemas[$"{Prefix}Group{Prefix}Numbered"]!["allOf"]![1]!.AsObject();
        numbered["properties"]!["$values"]!["items"].ShouldNotBeNull();
        numbered.ContainsKey("items").ShouldBeFalse();
    }

    [Fact]
    public async Task ATypeWithoutANameThatHasListsOfItselfHasAnEnd()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(static Node () => null!, static options => options.CreateSchemaReferenceId = static _ => null);

        // Assert
        var properties = ((JsonObject)document["paths"]!["/values"]!["get"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"]!)["properties"]!;
        ((string?)properties["first"]!["items"]!["type"]).ShouldBe("array");
        ((string?)properties["second"]!["items"]!["type"]).ShouldBe("array");
    }

    [Fact]
    public async Task AListOfItselfHasAnEnd()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Tree () => null!));

        // Assert
        var properties = schemas[Prefix + "Tree"]!["properties"]!;
        ((string?)properties["first"]!["type"]).ShouldBe("array");
        ((string?)properties["second"]!["type"]).ShouldBe("array");
    }

    private static async Task<JsonObject> ReadDocumentAsync(Delegate endpoint, Action<OpenApiOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, options => configure?.Invoke(options));

        await using var app = builder.Build();
        app.MapGet("/values", endpoint);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!.AsObject();
    }

    private static JsonObject SchemasOf(JsonObject document) => document["components"]!["schemas"]!.AsObject();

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

    public sealed record Cell(string Name, decimal Size);

    public sealed record Node(Node? Next, IReadOnlyList<IReadOnlyList<Node>> First, IReadOnlyList<IReadOnlyList<Node>> Second);

    public sealed record Tree(Tree? Parent, IReadOnlyList<BranchCollection> First, IReadOnlyList<BranchCollection> Second);

    public sealed class BranchCollection : List<BranchCollection>;

    public sealed record Twice<T>(Twice<T>? Parent, T First, T Second);

    public sealed record Outer(Twice<IReadOnlyList<IReadOnlyList<int>>> Inner, IReadOnlyList<IReadOnlyList<int>> Rows);

    public sealed record Sheet(
        Sheet? Parent,
        IReadOnlyList<int>? Header,
        IReadOnlyList<IReadOnlyList<int>> First,
        IReadOnlyList<IReadOnlyList<int>> Second);

    public sealed record Numbers(
        Numbers? Parent,
        IReadOnlyList<IReadOnlyList<int>> Rows,
        IReadOnlyList<IReadOnlyList<int>> OtherRows,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> Prices,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> OtherPrices);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Rows), "rows")]
    public abstract record Grid
    {
        public sealed record Rows(Rows? Parent, IReadOnlyList<IReadOnlyList<Cell>> First, IReadOnlyList<IReadOnlyList<Cell>> Second) : Grid;
    }

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record GridWrong(GridWrong? Parent, IReadOnlyList<IReadOnlyList<int>> First, IReadOnlyList<IReadOnlyList<int>> Second) : Error("Grid.Wrong", "The grid is wrong.");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record OuterWrong(Outer Outer) : Error("Outer.Wrong", "The grid is wrong.");

    public sealed record Family(Group Group, IReadOnlyList<Numbered> First, IReadOnlyList<Numbered> Second);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Numbered), "numbered")]
    [JsonDerivedType(typeof(Named), "named")]
    public abstract class Group;

    public sealed class Named : Group
    {
        public string Name { get; set; } = string.Empty;
    }

    public sealed class Numbered : Group, IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
