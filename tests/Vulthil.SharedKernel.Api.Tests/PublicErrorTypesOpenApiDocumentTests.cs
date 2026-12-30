using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the schemas of the types inside an error record with a <see cref="PublicErrorAttribute"/>. Each type has the same
/// component schema as in a normal answer, and the record refers to it.
/// </summary>
public sealed class PublicErrorTypesOpenApiDocumentTests : BaseUnitTestCase
{
    private const string Prefix = nameof(PublicErrorTypesOpenApiDocumentTests);
    private const string ComponentPath = "#/components/schemas/";

    /// <summary>
    /// An endpoint with an error record, and an endpoint that answers with the same types.
    /// </summary>
    public static TheoryData<Delegate, Delegate> EndpointsWithTheSameTypes
    {
        get
        {
            var endpoints = new TheoryData<Delegate, Delegate>
            {
                { ErrorOf<PayError>, static () => new PayAnswer(new Pay.Cash(1)) },
                { ErrorOf<TreeError>, static () => new TreeAnswer(new Node("a", null)) },
                { ErrorOf<ManyError>, static () => new ManyAnswer([], new Dictionary<string, Pay>(), null, [], new Dictionary<string, Node>(), null) },
                { ErrorOf<TwoErrors>, static () => new ManyAnswer([], new Dictionary<string, Pay>(), null, [], new Dictionary<string, Node>(), null) },
                { ErrorOf<Loop>, static () => new Loop(null, []) },
                { ErrorOf<PartsError>, static () => new PartsError([], [], []) },
                { ErrorOf<OwnerError>, static () => new OwnerError(new Owned(null, [])) },
                { ErrorOf<PackageError>, static () => new PackageAnswer(new ClientTypesOpenApiDocumentTests.Package.Empty()) },
                { ErrorOf<MovedError>, static () => new MovedAnswer(new SameNames.Orders.Address("Main Street"), new SameNames.Customers.Address("a@example.com")) },
                { ErrorOf<ShapeError>, static () => new ShapeAnswer(new Shape.Circle(1), new Parcel()) },
                { ErrorOf<ValuesError>, static () => new ValuesAnswer(null, new Money(1), null, Color.Red, null, null) },
            };
#if NET11_0_OR_GREATER
            endpoints.Add(ErrorOf<UnionError>, static () => new UnionAnswer(new Money(1)));
#endif

            return endpoints;
        }
    }

    [Theory]
    [MemberData(nameof(EndpointsWithTheSameTypes))]
    public async Task EveryReferenceHasAComponent(Delegate error, Delegate answer)
    {
        // Arrange & Act
        var documents = new[] { await ReadDocumentAsync(error), await ReadDocumentAsync(error, answer), await ReadDocumentAsync(answer, error) };

        // Assert
        foreach (var document in documents)
        {
            var references = ReferencesIn(document).ToArray();
            references.ShouldNotBeEmpty();
            references.Except(SchemasOf(document).Select(static schema => ComponentPath + schema.Key)).ShouldBeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(EndpointsWithTheSameTypes))]
    public async Task ATypeHasTheSchemaThatANormalAnswerGivesIt(Delegate error, Delegate answer)
    {
        // Arrange
        var expected = SchemasOf(await ReadDocumentAsync(answer)).Where(static schema => !schema.Key.EndsWith("Answer", StringComparison.Ordinal));

        // Act
        var schemas = SchemasOf(await ReadDocumentAsync(error));

        // Assert
        foreach (var (name, schema) in expected)
        {
            schemas[name].ShouldNotBeNull(name).ToJsonString().ShouldBe(schema!.ToJsonString());
        }
    }

    [Theory]
    [MemberData(nameof(EndpointsWithTheSameTypes))]
    public async Task TheOrderOfTheEndpointsDoesNotChangeTheSchemas(Delegate error, Delegate answer)
    {
        // Arrange & Act
        var errorFirst = await ReadDocumentAsync(error, answer);
        var answerFirst = await ReadDocumentAsync(answer, error);

        // Assert
        SchemasOf(errorFirst).ToJsonString().ShouldBe(SchemasOf(answerFirst).ToJsonString());
    }

    [Theory]
    [MemberData(nameof(EndpointsWithTheSameTypes))]
    public async Task NoSchemaAllowsAnyValue(Delegate error, Delegate answer)
    {
        // Arrange & Act
        var documents = new[] { await ReadDocumentAsync(error), await ReadDocumentAsync(error, answer), await ReadDocumentAsync(answer, error) };

        // Assert
        documents.SelectMany(static document => NodesIn(document)).ShouldAllBe(static node => !(node is JsonObject && node.AsObject().Count == 0));
    }

    [Fact]
    public async Task APolymorphicTypeInAnErrorRecordIsTheBaseOfItsCases()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<PayError>));

        // Assert
        ReferenceIn(PropertiesOf(schemas, "PayErrorData")["how"]!).ShouldBe("Pay");
        schemas[Prefix + "Pay"]!["discriminator"]!["mapping"]!.AsObject()
            .Select(static mapping => (mapping.Key, (string?)mapping.Value))
            .ShouldBe([("card", $"{ComponentPath}{Prefix}PayCard"), ("cash", $"{ComponentPath}{Prefix}PayCash")]);
        var card = schemas[Prefix + "PayCard"]!["allOf"]!;
        ReferenceIn(card[0]!).ShouldBe("Pay");
        card[1]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["number"]);
    }

    [Fact]
    public async Task ATypeThatContainsItselfRefersToItself()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<TreeError>));

        // Assert
        ReferenceIn(PropertiesOf(schemas, "TreeErrorData")["root"]!).ShouldBe("Node");
        ReferenceIn(NullableSchemaIn(schemas[Prefix + "Node"]!["properties"]!["next"]!)).ShouldBe("Node");
    }

    [Fact]
    public async Task AnErrorRecordRefersToTheTypesInItsCollectionsAndNullableProperties()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<ManyError>));

        // Assert
        var properties = PropertiesOf(schemas, "ManyErrorData");
        ReferenceIn(properties["pays"]!["items"]!).ShouldBe("Pay");
        ReferenceIn(properties["paysByName"]!["additionalProperties"]!).ShouldBe("Pay");
        ReferenceIn(NullableSchemaIn(properties["otherPay"]!)).ShouldBe("Pay");
        ReferenceIn(properties["nodes"]!["items"]!).ShouldBe("Node");
        ReferenceIn(properties["nodesByName"]!["additionalProperties"]!).ShouldBe("Node");
        ReferenceIn(NullableSchemaIn(properties["otherNode"]!)).ShouldBe("Node");
    }

    [Fact]
    public async Task TwoErrorRecordsReferToTheSameType()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<TwoErrors>));

        // Assert
        ReferenceIn(PropertiesOf(schemas, "RefusedData")["how"]!).ShouldBe("Pay");
        ReferenceIn(PropertiesOf(schemas, "LateData")["how"]!).ShouldBe("Pay");
        ReferenceIn(PropertiesOf(schemas, "RefusedData")["root"]!).ShouldBe("Node");
        ReferenceIn(PropertiesOf(schemas, "LateData")["root"]!).ShouldBe("Node");
    }

    [Fact]
    public async Task ARecordThatContainsItselfRefersToTheSchemaOfItsPlainValue()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<Loop>));

        // Assert
        var record = PropertiesOf(schemas, "LoopData");
        record.AsObject().Select(static property => property.Key).ShouldBe(["$type", "inner", "steps"]);
        ReferenceIn(NullableSchemaIn(record["inner"]!)).ShouldBe("Loop");
        var plainValue = schemas[Prefix + "Loop"]!["properties"]!;
        plainValue.AsObject().ContainsKey("code").ShouldBeTrue();
        plainValue.AsObject().ContainsKey("$type").ShouldBeFalse();
        ReferenceIn(NullableSchemaIn(plainValue["inner"]!)).ShouldBe("Loop");
    }

    [Fact]
    public async Task ARecordThatContainsItselfIsDescribedCompletely()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<PartsError>));

        // Assert
        ReferenceIn(PropertiesOf(schemas, "PartsErrorData")["parts"]!["items"]!).ShouldBe("PartsError");
        foreach (var properties in new[] { PropertiesOf(schemas, "PartsErrorData"), schemas[Prefix + "PartsError"]!["properties"]! })
        {
            ((string?)properties["steps"]!["items"]!["items"]!["format"]).ShouldBe("int32");
            ((string?)properties["otherSteps"]!["items"]!["items"]!["format"]).ShouldBe("int32");
        }
    }

    [Fact]
    public async Task ARecordThatDoesNotContainItselfHasNoSchemaOfItsPlainValue()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<PayError>));

        // Assert
        schemas.Select(static schema => schema.Key.Replace(Prefix, string.Empty, StringComparison.Ordinal))
            .ShouldBe(["ErrorData", "HttpValidationProblemDetails", "Pay", "PayCard", "PayCash", "PayErrorData", "ProblemDetails"], ignoreOrder: true);
    }

    [Fact]
    public async Task TwoTypesWithTheSameNameHaveTheirOwnSchemas()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<MovedError>));

        // Assert
        var properties = PropertiesOf(schemas, "MovedErrorData");
        schemas[ReferenceIn(properties["from"]!)]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["street"]);
        schemas[ReferenceIn(properties["to"]!)]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["email"]);
    }

    [Fact]
    public async Task ATypeWithTheNameOfAnErrorSchemaHasItsOwnSchema()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<Lost>));

        // Assert
        var record = (string)schemas["ErrorData"]!["discriminator"]!["mapping"]![nameof(Lost)]!;
        var properties = PropertiesOf(schemas, record.Replace(ComponentPath, string.Empty, StringComparison.Ordinal));
        schemas[ReferenceIn(properties["data"]!)]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["bytes"]);
        schemas[ReferenceIn(properties["cause"]!)]!["properties"]!.AsObject().Select(static property => property.Key).ShouldBe(["line"]);
    }

    [Fact]
    public async Task ADescriptionOfAPropertyIsNextToTheReference()
    {
        // Arrange & Act
        var schemas = SchemasOf(await ReadDocumentAsync(ErrorOf<PayError>));

        // Assert
        ((string?)PropertiesOf(schemas, "PayErrorData")["how"]!["description"]).ShouldBe("How the customer pays.");
    }

    [Fact]
    public async Task ATypeWithoutANameStaysInline()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(static options => options.CreateSchemaReferenceId = static _ => null, ErrorOf<ValuesError>);

        // Assert
        var properties = PropertiesOf(SchemasOf(document), "ValuesErrorData");
        ((string?)properties["after"]!["properties"]!["amount"]!["format"]).ShouldBe("decimal");
        ((string?)properties["before"]!["properties"]!["amount"]!["format"]).ShouldBe("decimal");
        ((string?)properties["otherColor"]!["type"]).ShouldBe("string");
        foreach (var nullable in new[] { "before", "color", "size", "count" })
        {
            properties[nullable]!["type"].ShouldBeOfType<JsonArray>().Select(static type => (string?)type).ShouldContain("null", nullable);
        }
    }

    private static Results<Ok<int>, ProblemHttpResult<TError>> ErrorOf<TError>()
        where TError : Error => new Outcome<int, TError>(1).ToIResult();

    private static Task<JsonObject> ReadDocumentAsync(params Delegate[] endpoints) => ReadDocumentAsync(static _ => { }, endpoints);

    private static async Task<JsonObject> ReadDocumentAsync(Action<OpenApiOptions> configure, params Delegate[] endpoints)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, configure);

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

    private static JsonNode PropertiesOf(JsonObject schemas, string errorSchema) => schemas[errorSchema]!["allOf"]![1]!["properties"]!;

    private static string ReferenceIn(JsonNode schema) =>
        ((string?)schema["$ref"]).ShouldNotBeNull().Replace(ComponentPath, string.Empty, StringComparison.Ordinal).Replace(Prefix, string.Empty, StringComparison.Ordinal);

    private static JsonNode NullableSchemaIn(JsonNode schema)
    {
        var choices = schema["oneOf"].ShouldNotBeNull().AsArray();
        choices.Count.ShouldBe(2);
        ((string?)choices[0]!["type"]).ShouldBe("null");

        return choices[1]!;
    }

    private static IEnumerable<string> ReferencesIn(JsonNode document) =>
        NodesIn(document).OfType<JsonValue>()
            .Where(static value => value.TryGetValue<string>(out var text) && text.StartsWith(ComponentPath, StringComparison.Ordinal))
            .Select(static value => (string)value!);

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

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Card), "card")]
    [JsonDerivedType(typeof(Cash), "cash")]
    public abstract record Pay
    {
        public sealed record Card(string Number) : Pay;

        public sealed record Cash(int Amount) : Pay;
    }

    [JsonDerivedType(typeof(Circle))]
    public abstract record Shape
    {
        public sealed record Circle(int Radius) : Shape;
    }

    [JsonDerivedType(typeof(Letter), "letter")]
    public record Parcel
    {
        public int Weight { get; init; }

        public sealed record Letter(int Pages) : Parcel;
    }

    public sealed record Node(string Name, Node? Next);

    public readonly record struct Money(decimal Amount);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record PayError([property: Description("How the customer pays.")] Pay How) : Error("Pay.Failed", "Failed");

    public sealed record PayAnswer([property: Description("How the customer pays.")] Pay How);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record TreeError(Node Root) : Error("Tree.Failed", "Failed");

    public sealed record TreeAnswer(Node Root);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record ManyError(
        IReadOnlyList<Pay> Pays,
        IReadOnlyDictionary<string, Pay> PaysByName,
        Pay? OtherPay,
        IReadOnlyList<Node> Nodes,
        IReadOnlyDictionary<string, Node> NodesByName,
        Node? OtherNode) : Error("Many.Failed", "Failed");

    public sealed record ManyAnswer(
        IReadOnlyList<Pay> Pays,
        IReadOnlyDictionary<string, Pay> PaysByName,
        Pay? OtherPay,
        IReadOnlyList<Node> Nodes,
        IReadOnlyDictionary<string, Node> NodesByName,
        Node? OtherNode);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public abstract record TwoErrors(string Code) : Error(Code, "Failed");

    public sealed record Refused(Pay How, Node Root) : TwoErrors("Two.Refused");

    public sealed record Late(Pay How, Node Root) : TwoErrors("Two.Late");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record Loop(Loop? Inner, IReadOnlyList<int> Steps) : Error("Loop.Failed", "Failed");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record PartsError(
        IReadOnlyList<PartsError> Parts,
        IReadOnlyList<IReadOnlyList<int>> Steps,
        IReadOnlyList<IReadOnlyList<int>> OtherSteps) : Error("Parts.Failed", "Failed");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record OwnerError(Owned Owned) : Error("Owner.Failed", "Failed");

    public sealed record Owned(OwnerError? Owner, IReadOnlyList<int> Steps);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record PackageError(ClientTypesOpenApiDocumentTests.Package Package) : Error("Package.Failed", "Failed");

    public sealed record PackageAnswer(ClientTypesOpenApiDocumentTests.Package Package);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record Lost(SameNames.LostData Data, SameNames.ErrorData Cause) : Error("Lost.Failed", "Failed");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record MovedError(SameNames.Orders.Address From, SameNames.Customers.Address To) : Error("Moved.Failed", "Failed");

    public sealed record MovedAnswer(SameNames.Orders.Address From, SameNames.Customers.Address To);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record ShapeError(Shape Shape, Parcel Parcel) : Error("Shape.Failed", "Failed");

    public sealed record ShapeAnswer(Shape Shape, Parcel Parcel);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record ValuesError(Money? Before, Money After, Color? Color, Color OtherColor, Size? Size, int? Count) : Error("Values.Failed", "Failed");

    public sealed record ValuesAnswer(Money? Before, Money After, Color? Color, Color OtherColor, Size? Size, int? Count);

#if NET11_0_OR_GREATER
    internal union Price(Money, Node);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    internal sealed record UnionError(Price Price) : Error("Union.Failed", "Failed");

    internal sealed record UnionAnswer(Price Price);
#endif
}
