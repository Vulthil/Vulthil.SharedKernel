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
/// Pins the components of the cases of a JSON polymorphic type. Each case has a component of its own, also a list and a
/// dictionary, and the discriminator of the type refers to it.
/// </summary>
public sealed class PolymorphicCasesOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(PolymorphicCasesOpenApiDocumentTests);

    public static TheoryData<Delegate, string> EndpointsWithACollectionCase => new()
    {
        { static IStock () => null!, "IStock" },
        { static () => new List<IStock>(), "IStock" },
        { static Warehouse () => null!, "IStock" },
        { static Warehouse? () => null, "IStock" },
        { static () => new Outcome<int, StockWrong>(1).ToIResult(), "IStock" },
        { static ITariff () => null!, "ITariff" },
        { static () => new Dictionary<string, ITariff>(), "ITariff" },
        { static IMessage () => null!, "IMessage" },
        { static ISeries () => null!, "ISeries" },
        { static Depot () => null!, "IStore" },
#if NET11_0_OR_GREATER
        { static Delivery () => new Refusal("Sold out"), "IStock" },
#endif
    };

    [Theory]
    [MemberData(nameof(EndpointsWithACollectionCase))]
    public async Task EachValueOfTheDiscriminatorRefersToTheComponentOfItsCase(Delegate endpoint, string name)
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(endpoint));

        // Assert
        var mapping = schemas[Prefix + name]!["discriminator"]!["mapping"]!.AsObject();
        var references = mapping.Select(static entry => (string)entry.Value!).ToArray();
        references.ShouldBeUnique();
        references.ShouldAllBe(static reference => reference.StartsWith("#/components/schemas/", StringComparison.Ordinal));
        references.ShouldAllBe(reference => schemas.ContainsKey(NameIn(reference)));
        references.ShouldNotContain($"#/components/schemas/{Prefix}{name}");
    }

    [Fact]
    public async Task ACaseThatIsAListInheritsFromItsTypeAndHasTheValues()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static IStock () => null!));

        // Assert
        var stock = schemas[Prefix + "IStock"]!;
        ((string?)stock["discriminator"]!["mapping"]!["fees"]).ShouldBe($"#/components/schemas/{Prefix}IStockFeeCollection");
        stock.AsObject().ContainsKey("anyOf").ShouldBeFalse();
        var fees = schemas[Prefix + "IStockFeeCollection"]!["allOf"]!;
        ((string?)fees[0]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}IStock");
        var values = fees[1]!["properties"]!["$values"]!;
        ((string?)values["type"]).ShouldBe("array");
        ((string?)values["items"]!["oneOf"]![1]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
    }

    [Fact]
    public async Task NumbersOfTheCasesAreNumbersInTheSchemaOfTheirType()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static IScore () => null!));

        // Assert
        var score = schemas[Prefix + "IScore"]!;
        score["discriminator"]!["mapping"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["1", "-2"]);
        var discriminator = score["properties"]!["$type"]!.AsObject();
        discriminator.ToJsonString().ShouldBe("""{"type":"integer"}""");
    }

    [Fact]
    public async Task TheSchemaOfATypeWithNumbersAndTextsListsTheValuesOfItsCases()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static IGrade () => null!));

        // Assert
        var discriminator = schemas[Prefix + "IGrade"]!["properties"]!["$type"]!;
        discriminator["type"]!.AsArray().Select(static type => (string?)type).ShouldBe(["integer", "string"]);
        discriminator["enum"]!.ToJsonString().ShouldBe("""["a",2,"3"]""");
        schemas[$"{Prefix}IGrade{Prefix}Points"]!["allOf"]![1]!["properties"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["count"]);
    }

    [Fact]
    public async Task ATypeWithANumberAndATextWithTheSameCharactersHasNoDiscriminator()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static IVote () => null!));

        // Assert
        var vote = schemas[Prefix + "IVote"]!;
        vote["discriminator"].ShouldBeNull();
        vote["anyOf"]!.AsArray().Select(static choice => (string?)choice!["$ref"]).ShouldBe(
            [$"#/components/schemas/{Prefix}IVote{Prefix}Yes", $"#/components/schemas/{Prefix}IVote{Prefix}No"]);
        schemas[$"{Prefix}IVote{Prefix}Yes"]!["properties"]!["$type"]!["enum"]!.ToJsonString().ShouldBe("[1]");
        schemas[$"{Prefix}IVote{Prefix}No"]!["properties"]!["$type"]!["enum"]!.ToJsonString().ShouldBe("""["1"]""");
    }

    [Fact]
    public async Task ABaseTypeThatIsNotOneOfItsCasesHasNoDiscriminator()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Boat () => null!));

        // Assert
        var boat = schemas[Prefix + "Boat"]!;
        boat["discriminator"].ShouldBeNull();
        boat["anyOf"]!.AsArray().Select(static choice => (string?)choice!["$ref"]).ShouldBe(
            [$"#/components/schemas/{Prefix}Boat{Prefix}Ship", $"#/components/schemas/{Prefix}BoatBase"]);
        var ship = schemas[$"{Prefix}Boat{Prefix}Ship"]!;
        ship["properties"]!["kind"]!["enum"]!.ToJsonString().ShouldBe("""["ship"]""");
        ship["required"]!.AsArray().Select(static name => (string?)name).ShouldContain("kind");
        schemas[Prefix + "BoatBase"]!["properties"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["name"]);
    }

    [Fact]
    public async Task ATypeWithACaseThatIsADictionaryStaysAChoice()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static ITariff () => null!));

        // Assert
        var tariff = schemas[Prefix + "ITariff"]!;
        ((string?)tariff["discriminator"]!["mapping"]!["prices"]).ShouldBe($"#/components/schemas/{Prefix}ITariff{Prefix}PriceDictionary");
        tariff["anyOf"]!.AsArray().Select(static choice => (string?)choice!["$ref"]).ShouldBe(
            [$"#/components/schemas/{Prefix}ITariff{Prefix}PriceDictionary", $"#/components/schemas/{Prefix}ITariff{Prefix}Flat"]);
        var prices = schemas[$"{Prefix}ITariff{Prefix}PriceDictionary"]!;
        ((string?)prices["properties"]!["$type"]!["enum"]![0]).ShouldBe("prices");
        ((string?)prices["additionalProperties"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
    }

    [Fact]
    public async Task ATypeWithACaseWithoutADiscriminatorStaysAChoice()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static IMessage () => null!));

        // Assert
        var message = schemas[Prefix + "IMessage"]!;
        message["discriminator"]!["mapping"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["text", "lines"]);
        message["anyOf"]!.AsArray().Select(static choice => (string?)choice!["$ref"]).ShouldBe(
        [
            $"#/components/schemas/{Prefix}IMessage{Prefix}Text",
            $"#/components/schemas/{Prefix}IMessage{Prefix}LineCollection",
            $"#/components/schemas/{Prefix}IMessage{Prefix}Number",
        ]);
        ((string?)schemas[$"{Prefix}IMessage{Prefix}LineCollection"]!["properties"]!["$values"]!["items"]!["type"]).ShouldBe("string");
    }

    [Fact]
    public async Task AListThatIsNotUsedAsACaseHasNoComponent()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Warehouse () => null!));

        // Assert
        var fees = schemas[Prefix + "Warehouse"]!["properties"]!["fees"]!;
        ((string?)fees["type"]).ShouldBe("array");
        fees["items"].ShouldNotBeNull();
        schemas.Count(static schema => schema.Key.EndsWith("FeeCollection", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task TwoCasesWithTheSameSimpleNameHaveTheirOwnComponents()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static ISeries () => null!));

        // Assert
        ((string?)schemas[$"{Prefix}ISeries{Prefix}WholeItemCollection"]!["allOf"]![1]!["properties"]!["$values"]!["items"]!["format"]).ShouldBe("int32");
        ((string?)schemas[$"{Prefix}ISeries{Prefix}ExactItemCollection"]!["allOf"]![1]!["properties"]!["$values"]!["items"]!["format"]).ShouldBe("decimal");
    }

    [Theory]
    [InlineData("shelf", "IStockShelf", "money")]
    [InlineData("fees", "IStockFeeCollection", "$values")]
    public async Task ACaseDoesNotUseTheComponentOfAnotherTypeWithTheSameName(string discriminator, string name, string property)
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Rack () => null!));

        // Assert
        schemas[Prefix + name]!["properties"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["text"]);
        var reference = (string)schemas[Prefix + "IStock"]!["discriminator"]!["mapping"]![discriminator]!;
        reference.ShouldBe($"#/components/schemas/{Prefix}{name}2");
        schemas[NameIn(reference)]!["allOf"]![1]!["properties"]!.AsObject().Select(static entry => entry.Key).ShouldBe([property]);
    }

    [Fact]
    public async Task ABaseClassAsACaseDoesNotUseTheComponentOfAnotherTypeWithTheSameName()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(static Shipment () => null!));

        // Assert
        schemas[Prefix + "ParcelBase"]!["properties"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["text"]);
        var reference = (string)schemas[Prefix + "Parcel"]!["anyOf"]![1]!["$ref"]!;
        reference.ShouldBe($"#/components/schemas/{Prefix}ParcelBase2");
        schemas[NameIn(reference)]!["properties"]!.AsObject().Select(static entry => entry.Key).ShouldBe(["weight"]);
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

    private static string NameIn(string reference) => reference.Split('/')[^1];

    public readonly record struct Money(decimal Amount);

    [JsonDerivedType(typeof(FeeCollection), "fees")]
    [JsonDerivedType(typeof(Shelf), "shelf")]
    public interface IStock
    {
#pragma warning disable S1939 // The analyzer reads the outer interface as an interface of the list, which it is not.
        sealed class FeeCollection : List<Money?>, IStock;
#pragma warning restore S1939

        sealed record Shelf(Money Money) : IStock;
    }

    public sealed record Warehouse(IStock Main, IReadOnlyList<IStock> Others, IStock.FeeCollection Fees);

#pragma warning disable S101 // The names are the names of the interface and its cases together.
    public sealed record IStockShelf(string Text);

    public sealed record IStockFeeCollection(string Text);
#pragma warning restore S101

    public sealed record Rack(IStockShelf Shelf, IStockFeeCollection Fees, IStock Stock);

    [JsonDerivedType(typeof(Letter), "letter")]
    public record Parcel(int Weight);

    public sealed record Letter(int Weight, string Address) : Parcel(Weight);

    public sealed record ParcelBase(string Text);

    public sealed record Shipment(ParcelBase Label, Parcel Parcel);

    [JsonDerivedType(typeof(PriceDictionary), "prices")]
    [JsonDerivedType(typeof(Flat), "flat")]
    public interface ITariff;

    public sealed class PriceDictionary : Dictionary<string, Money>, ITariff;

    public sealed record Flat(Money Price) : ITariff;

    [JsonDerivedType(typeof(Text), "text")]
    [JsonDerivedType(typeof(LineCollection), "lines")]
    [JsonDerivedType(typeof(Number))]
    public interface IMessage;

    public sealed record Text(string Value) : IMessage;

    public sealed class LineCollection : List<string>, IMessage;

    public sealed record Number(int Value) : IMessage;

    [JsonDerivedType(typeof(Win), 1)]
    [JsonDerivedType(typeof(Loss), -2)]
    public interface IScore;

    public sealed record Win(int Goals) : IScore;

    public sealed record Loss(string Reason) : IScore;

    [JsonDerivedType(typeof(Letters), "a")]
    [JsonDerivedType(typeof(Points), 2)]
    [JsonDerivedType(typeof(Passed), "3")]
    public interface IGrade;

    public sealed record Letters(string Value) : IGrade;

    public sealed record Points(int Count) : IGrade;

    public sealed record Passed(bool Value) : IGrade;

    [JsonDerivedType(typeof(Yes), 1)]
    [JsonDerivedType(typeof(No), "1")]
    public interface IVote;

    public sealed record Yes(string Text) : IVote;

    public sealed record No(string Text) : IVote;

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Ship), "ship")]
    public record Boat(string Name);

    public sealed record Ship(string Name, int Masts) : Boat(Name);

    [JsonDerivedType(typeof(Whole.ItemCollection), "whole")]
    [JsonDerivedType(typeof(Exact.ItemCollection), "exact")]
    public interface ISeries;

    public static class Whole
    {
        public sealed class ItemCollection : List<int>, ISeries;
    }

    public static class Exact
    {
        public sealed class ItemCollection : List<decimal>, ISeries;
    }

    // The first schema of the interface in this document is an empty one, which gets its cases from a second one.
    [JsonDerivedType(typeof(BoxCollection), "boxes")]
    public interface IStore;

    public sealed class BoxCollection : List<Box>, IStore;

    public sealed record Box(Depot Depot, IStore Store);

    public sealed record Aisle(Box Box);

    public sealed record Zone(Aisle? Aisle);

    public sealed record Depot(Zone Zone, IStore? Store);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record StockWrong(IStock Stock) : Error("Stock.Wrong", "The stock is wrong.");

#if NET11_0_OR_GREATER
    public sealed record Refusal(string Reason);

    internal union Delivery(IStock, Refusal);
#endif
}
