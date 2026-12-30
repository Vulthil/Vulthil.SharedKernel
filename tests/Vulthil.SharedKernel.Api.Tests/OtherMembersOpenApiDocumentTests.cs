using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the schemas of the types whose JSON can have members without a property. Such a schema has an empty
/// <c>additionalProperties</c>, which allows any value.
/// </summary>
public sealed class OtherMembersOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(OtherMembersOpenApiDocumentTests);

    public static TheoryData<Delegate, string> EndpointsWithExtensionData => new()
    {
        { static WithObjects () => null!, "WithObjects" },
        { static WithElements () => null!, "WithElements" },
        { static WithInterface () => null!, "WithInterface" },
        { static WithNode () => null!, "WithNode" },
        { static Derived () => null!, "Derived" },
        { static WithStruct () => default, "WithStruct" },
        { static WithStruct? () => null, "WithStruct" },
        { static () => new List<WithNode>(), "WithNode" },
        { static Tree () => null!, "Tree" },
        { static () => new Outcome<int, OrderWrong>(1).ToIResult(), "WithNode" },
    };

    [Theory]
    [MemberData(nameof(EndpointsWithExtensionData))]
    public async Task ATypeWithExtensionDataAllowsOtherMembers(Delegate endpoint, string name)
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(endpoint);

        // Assert
        ShouldAllowOtherMembers(schemas[Prefix + name]!);
    }

    [Fact]
    public async Task ATypeWithExtensionDataAllowsOtherMembersWhenTheApplicationRefusesThem()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static WithNode () => null!, static options => options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);

        // Assert
        ShouldAllowOtherMembers(schemas[Prefix + "WithNode"]!);
    }

    [Fact]
    public async Task APublicErrorRecordWithExtensionDataAllowsOtherMembers()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static () => new Outcome<int, OrderWrong>(1).ToIResult());

        // Assert
        ShouldAllowOtherMembers(schemas["OrderWrongData"]!["allOf"]![1]!);
    }

    [Fact]
    public async Task ACaseThatIsADictionaryOfAnyValueInheritsFromItsTypeAndAllowsOtherMembers()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static IBag () => null!);

        // Assert
        foreach (var name in new[] { "Objects", "Elements", "NullableElements", "Open" })
        {
            var parts = schemas[$"{Prefix}IBag{Prefix}{name}"]!["allOf"]!;
            ((string?)parts[0]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}IBag");
            ShouldAllowOtherMembers(parts[1]!);
        }

        ShouldSayNothingAboutOtherMembers(schemas[Prefix + "IBag"]!);
        ShouldSayNothingAboutOtherMembers(schemas[$"{Prefix}IBag{Prefix}Shelf"]!["allOf"]![1]!);
    }

    [Fact]
    public async Task EachCaseOfABaseTypeWithExtensionDataAllowsOtherMembers()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static Animal () => null!);

        // Assert
        ShouldAllowOtherMembers(schemas[Prefix + "Animal"]!);
        ShouldAllowOtherMembers(schemas[$"{Prefix}Animal{Prefix}Cat"]!["allOf"]![1]!);
    }

    [Fact]
    public async Task ACaseThatIsADictionaryOfOneTypeKeepsTheTypeOfItsValues()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static ITariff () => null!);

        // Assert
        schemas[Prefix + "ITariff"]!["anyOf"]!.AsArray().Count.ShouldBe(2);
        ((string?)schemas[$"{Prefix}ITariff{Prefix}Prices"]!["additionalProperties"]!["format"]).ShouldBe("decimal");
        ShouldAllowOtherMembers(schemas[$"{Prefix}ITariff{Prefix}OpenTariff"]!);
    }

    [Fact]
    public async Task ATypeWithoutOtherMembersSaysNothingAboutThem()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static Closed () => null!);

        // Assert
        var closed = schemas[Prefix + "Closed"]!;
        ShouldSayNothingAboutOtherMembers(closed);
        closed["properties"]!["values"]!.ToJsonString().ShouldBe("""{"type":"object"}""");
        closed["properties"]!["bag"]!.ToJsonString().ShouldBe("""{"type":"object"}""");
    }

    [Fact]
    public async Task ProblemDetailsSayNothingAboutOtherMembers()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(static ProblemDetails () => null!);

        // Assert
        ShouldSayNothingAboutOtherMembers(schemas["ProblemDetails"]!);
    }

    private static void ShouldAllowOtherMembers(JsonNode schema) =>
        (schema["additionalProperties"]?.ToJsonString()).ShouldBe("{}", schema.ToJsonString());

    private static void ShouldSayNothingAboutOtherMembers(JsonNode schema) => schema.AsObject().ContainsKey("additionalProperties").ShouldBeFalse();

    private static async Task<JsonObject> ReadSchemasAsync(Delegate endpoint, Action<JsonSerializerOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices();
        builder.Services.ConfigureHttpJsonOptions(options => configure?.Invoke(options.SerializerOptions));

        await using var app = builder.Build();
        app.MapGet("/values", endpoint);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!["components"]!["schemas"]!.AsObject();
    }

    public sealed record WithObjects(string Name)
    {
        [JsonExtensionData]
        public Dictionary<string, object>? More { get; init; }
    }

    public sealed record WithElements(string Name)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? More { get; init; }
    }

    public sealed record WithInterface(string Name)
    {
        [JsonExtensionData]
        public IDictionary<string, object>? More { get; init; }
    }

    public sealed record WithNode(string Name)
    {
        [JsonExtensionData]
        public JsonObject? More { get; init; }
    }

    public abstract record Base
    {
        [JsonExtensionData]
        public IDictionary<string, JsonElement>? More { get; init; }
    }

    public sealed record Derived(string Name) : Base;

    public readonly record struct WithStruct(string Name)
    {
        [JsonExtensionData]
        public Dictionary<string, object>? More { get; init; }
    }

    public sealed record Tree(string Name, IReadOnlyList<IReadOnlyList<Tree>> Rows, IReadOnlyList<IReadOnlyList<Tree>> OtherRows)
    {
        [JsonExtensionData]
        public Dictionary<string, object>? More { get; init; }
    }

    [JsonDerivedType(typeof(Objects), "objects")]
    [JsonDerivedType(typeof(Elements), "elements")]
    [JsonDerivedType(typeof(NullableElements), "nullable")]
    [JsonDerivedType(typeof(Open), "open")]
    [JsonDerivedType(typeof(Shelf), "shelf")]
    public interface IBag;

    public sealed class Objects : Dictionary<string, object>, IBag;

    public sealed class Elements : Dictionary<string, JsonElement>, IBag;

    public sealed class NullableElements : Dictionary<string, JsonElement?>, IBag;

    public sealed record Open(string Name) : IBag
    {
        [JsonExtensionData]
        public Dictionary<string, object>? More { get; init; }
    }

    public sealed record Shelf(string Place) : IBag;

    [JsonDerivedType(typeof(Cat), "cat")]
    [JsonDerivedType(typeof(Dog), "dog")]
    public abstract record Animal
    {
        [JsonExtensionData]
        public Dictionary<string, object>? More { get; init; }
    }

    public sealed record Cat(string Name) : Animal;

    public sealed record Dog(int Age) : Animal;

    [JsonDerivedType(typeof(Prices), "prices")]
    [JsonDerivedType(typeof(OpenTariff), "open")]
    public interface ITariff;

    public sealed class Prices : Dictionary<string, decimal>, ITariff;

    public sealed class OpenTariff : Dictionary<string, object>, ITariff;

    public sealed record Closed(string Name, Dictionary<string, object> Values, Objects Bag);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record OrderWrong(WithNode Node) : Error("Order.Wrong", "The order is wrong.")
    {
        [JsonExtensionData]
        public Dictionary<string, object>? More { get; init; }
    }
}
