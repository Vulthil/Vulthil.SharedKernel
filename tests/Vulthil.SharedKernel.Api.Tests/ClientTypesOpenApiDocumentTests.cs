using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vulthil.Results;
using Vulthil.xUnit;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Vulthil.SharedKernel.Api.Tests;

/// <summary>
/// Pins the parts of a generated OpenAPI document that a client generator needs to choose the right type: the type of an
/// enum that is sent as text, the format of a <see cref="decimal"/>, the base type of a JSON polymorphic type, and the
/// properties and items that can be null.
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

    public static TheoryData<Delegate> EndpointsWhereANullableTextEnumComesFirst => new(
        static () => new Paint(null, Color.Red),
        static ([FromQuery] Color? color) => 1,
        static ([FromQuery] Color? color, [FromQuery] Color otherColor) => 1,
        static ([FromBody] Color? color) => 1,
        static Color? () => null,
        static () => new List<Color?>(),
        static () => new Dictionary<string, Color?>(),
        static () => new Room(null));

    [Theory]
    [MemberData(nameof(EndpointsWhereANullableTextEnumComesFirst))]
    public async Task TheSchemaOfATextEnumHasNoNullWhenANullableOneComesFirst(Delegate endpoint)
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/paint", endpoint));

        // Assert
        TypesOf(schemas[Prefix + "Color"]!).ShouldBe(["string"]);
        schemas[Prefix + "Color"]!["enum"]!.AsArray().Select(static value => (string?)value).ShouldBe(["Red", "Blue"]);
    }

    [Fact]
    public async Task OnlyTheNullablePropertyOfATextEnumCanBeNull()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/paint", static () => new Paint(null, Color.Red)));

        // Assert
        var properties = schemas[Prefix + "Paint"]!["properties"]!;
        NullableReferenceIn(properties["undercoat"]!).ShouldBe("Color");
        ((string?)properties["topcoat"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Color");
    }

    [Fact]
    public async Task ATextEnumWithoutASchemaOfItsOwnIsNullableWhereItCanBeNull()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(
            host => host.MapPost("/paint", static ([FromBody] List<Color?> colors) => new Paint(null, Color.Red)),
            configureOpenApi: static options => options.CreateSchemaReferenceId = static _ => null);

        // Assert
        var operation = document["paths"]!["/paint"]!["post"]!;
        var properties = JsonSchemaOf(operation["responses"]!["200"]!)["properties"]!;
        ShouldBeANullableColor(properties["undercoat"]!);
        ShouldBeANullableColor(JsonSchemaOf(operation["requestBody"]!)["items"]!);
        TypesOf(properties["topcoat"]!).ShouldBe(["string"]);
        properties["topcoat"]!["enum"]!.AsArray().Select(static value => (string?)value).ShouldBe(["Red", "Blue"]);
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

    [Fact]
    public async Task TheMembersOfANullableStructHaveTheirTypes()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/invoice", () => new Invoice(new Money(1, 2, Color.Red))));

        // Assert
        var properties = schemas[Prefix + "Money"]!["properties"]!;
        ((string?)properties["amount"]!["format"]).ShouldBe("decimal");
        ((string?)properties["tax"]!["format"]).ShouldBe("decimal");
        TypesOf(schemas[Prefix + "Color"]!).ShouldBe(["string"]);
    }

    [Fact]
    public async Task TheTypesInsideTheMembersOfANullableStructAreCompleteToo()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/quote", static () => new Quote(null)));

        // Assert
        var properties = schemas[Prefix + "Terms"]!["properties"]!;
        ((string?)properties["steps"]!["items"]!["format"]).ShouldBe("decimal");
        ((string?)properties["rates"]!["additionalProperties"]!["format"]).ShouldBe("decimal");
        ((string?)schemas[Prefix + "Price"]!["properties"]!["amount"]!["format"]).ShouldBe("decimal");
        ((string?)schemas[Prefix + "Money"]!["properties"]!["amount"]!["format"]).ShouldBe("decimal");
        TypesOf(schemas[Prefix + "Color"]!).ShouldBe(["string"]);
        ((string?)schemas[Prefix + "DiscountPercentage"]!["allOf"]![1]!["properties"]!["value"]!["format"]).ShouldBe("decimal");
    }

    [Fact]
    public async Task AProblemInANullableStructHasTheErrorMembers()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/attempt", static Attempt? () => null));

        // Assert
        var properties = schemas[nameof(ProblemDetails)]!["properties"]!.AsObject();
        properties.ContainsKey("errors").ShouldBeTrue();
        properties.ContainsKey("errorCodes").ShouldBeTrue();
    }

    [Fact]
    public async Task ANullableStructThatContainsItselfIsDescribed()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/branch", static Branch? () => null));

        // Assert
        var properties = schemas[Prefix + "Branch"]!["properties"]!;
        ((string?)properties["weight"]!["format"]).ShouldBe("decimal");
        NullableReferenceIn(properties["children"]!["items"]!).ShouldBe("Branch");
    }

    [Fact]
    public async Task ACollectionThatThePolymorphicTypeHasTwiceIsDescribedEachTime()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/package", static Package () => new Package.Empty()));

        // Assert
        var pallet = PropertiesOfCase(schemas, "PackagePallet");
        PartsIn(pallet["reserve"]!["additionalProperties"]!).ShouldBe($"#/components/schemas/{Prefix}Part");
        TypesOf(pallet["columns"]!["items"]!).ShouldBe(["array"]);
        ((string?)pallet["columns"]!["items"]!["items"]!["format"]).ShouldBe("int32");
        PartsIn(PropertiesOfCase(schemas, "PackageBox")["parts"]!).ShouldBe($"#/components/schemas/{Prefix}Part");
    }

    [Fact]
    public async Task ACollectionThatCanBeNullStaysSo()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/package", static Package () => new Package.Empty()));

        // Assert
        var spares = PropertiesOfCase(schemas, "PackageNested")["spares"]!;
        TypesOf(spares).ShouldBe(["null", "array"], ignoreOrder: true);
        PartsIn(spares).ShouldBe($"#/components/schemas/{Prefix}Part");
    }

    [Fact]
    public async Task ACaseCanContainAListOfItselfAndOfItsBase()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/package", static Package () => new Package.Empty()));

        // Assert
        var nested = PropertiesOfCase(schemas, "PackageNested");
        ((string?)nested["same"]!["items"]!["$ref"]).ShouldBe("#/components/schemas/Nested");
        ((string?)nested["any"]!["items"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Package");
        ((string?)schemas["Nested"]!["properties"]!["same"]!["items"]!["$ref"]).ShouldBe("#/components/schemas/Nested");
        ((string?)schemas["Nested"]!["properties"]!["any"]!["items"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Package");
    }

    [Fact]
    public async Task AValueOfAnyTypeStaysASchemaWithoutAType()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/note", static () => new Note(1, [])));

        // Assert
        var properties = schemas[Prefix + "Note"]!["properties"]!;
        properties["value"]!.AsObject().ShouldBeEmpty();
        TypesOf(properties["others"]!).ShouldBe(["array"]);
    }

    [Fact]
    public async Task AnItemOfANullableStructOrEnumIsNullable()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/bill", static () => new Bill([], new Dictionary<string, Money?>(), [], [], [], null, [])));

        // Assert
        var properties = schemas[Prefix + "Bill"]!["properties"]!;
        NullableReferenceIn(properties["fees"]!["items"]!).ShouldBe("Money");
        NullableReferenceIn(properties["feesByName"]!["additionalProperties"]!).ShouldBe("Money");
        NullableReferenceIn(properties["colors"]!["items"]!).ShouldBe("Color");
        NullableReferenceIn(properties["sizes"]!["items"]!).ShouldBe("Size");
        NullableReferenceIn(properties["rows"]!["items"]!["items"]!).ShouldBe("Money");
        NullableReferenceIn(properties["refunds"]!["items"]!).ShouldBe("Money");
        ((string?)properties["totals"]!["items"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
    }

    [Fact]
    public async Task AnItemOfAWholeBodyOrAnswerIsNullableToo()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host => host.MapPost("/fees", static ([FromBody] List<Money?> fees) => new Dictionary<string, Money?>()));

        // Assert
        var operation = document["paths"]!["/fees"]!["post"]!;
        NullableReferenceIn(JsonSchemaOf(operation["requestBody"]!)["items"]!).ShouldBe("Money");
        NullableReferenceIn(JsonSchemaOf(operation["responses"]!["200"]!)["additionalProperties"]!).ShouldBe("Money");
    }

    [Fact]
    public async Task AnItemOfAListInTheAddressIsNullableOnce()
    {
        // Arrange & Act
        var document = await ReadDocumentAsync(host => host.MapGet("/paint", static ([FromQuery] Color?[] colors) => colors.Length));

        // Assert
        var parameter = document["paths"]!["/paint"]!["get"]!["parameters"]!.AsArray().ShouldHaveSingleItem()!;
        NullableReferenceIn(parameter["schema"]!["items"]!).ShouldBe("Color");
    }

    [Fact]
    public async Task AnItemOfACollectionThatThePolymorphicTypeHasTwiceIsNullable()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/payment", static Payment () => new Payment.Card([], [])));

        // Assert
        var card = PropertiesOfCase(schemas, "PaymentCard");
        var cash = PropertiesOfCase(schemas, "PaymentCash");
        NullableReferenceIn(card["fees"]!["items"]!).ShouldBe("Money");
        NullableReferenceIn(card["rows"]!["items"]!["items"]!).ShouldBe("Color");
        NullableReferenceIn(cash["fees"]!["items"]!).ShouldBe("Money");
        NullableReferenceIn(cash["rows"]!["items"]!["items"]!).ShouldBe("Color");
        NullableReferenceIn(cash["feesByName"]!["additionalProperties"]!["items"]!).ShouldBe("Money");
    }

    [Fact]
    public async Task AnItemInAnErrorRecordIsNullable()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapGet("/fees", static () => new Outcome<int, FeesTooHigh>(1).ToIResult()));

        // Assert
        NullableReferenceIn(schemas["FeesTooHighData"]!["allOf"]![1]!["properties"]!["fees"]!["items"]!).ShouldBe("Money");
    }

    [Fact]
    public async Task APropertyOfAnErrorRecordIsNullableWhenItsTypeIs()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapGet("/refund", static () => new Outcome<int, RefundRefused>(1).ToIResult()));

        // Assert
        var properties = schemas["RefundRefusedData"]!["allOf"]![1]!["properties"]!;
        NullableReferenceIn(properties["before"]!).ShouldBe("Money");
        ((string?)properties["after"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Money");
        NullableReferenceIn(properties["size"]!).ShouldBe("Size");
        NullableReferenceIn(properties["price"]!).ShouldBe("Price");
        TypesOf(properties["count"]!).ShouldContain("null");
        properties["count"]!.AsObject().ContainsKey("oneOf").ShouldBeFalse();
        NullableReferenceIn(properties["color"]!).ShouldBe("Color");
        ((string?)properties["otherColor"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Color");
    }

    [Fact]
    public async Task APropertyInsideAPropertyOfAnErrorRecordIsNullableWhenItsTypeIs()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapGet("/refund", static () => new Outcome<int, InvoicesWrong>(1).ToIResult()));

        // Assert
        var properties = schemas["InvoicesWrongData"]!["allOf"]![1]!["properties"]!;
        ((string?)properties["others"]!["items"]!["$ref"]).ShouldBe((string?)properties["invoice"]!["$ref"]);
        NullableReferenceIn(schemas[Prefix + "Invoice"]!["properties"]!["total"]!).ShouldBe("Money");
        NullableReferenceIn(properties["paint"]!).ShouldBe("Paint");
        var paint = schemas[Prefix + "Paint"]!["properties"]!;
        NullableReferenceIn(paint["undercoat"]!).ShouldBe("Color");
        ((string?)paint["topcoat"]!["$ref"]).ShouldBe($"#/components/schemas/{Prefix}Color");
    }

    [Fact]
    public async Task AnInlineItemThatAllowsNullStaysAsItIs()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(host => host.MapPost("/note", static () => new Numbers([])));

        // Assert
        var items = schemas[Prefix + "Numbers"]!["properties"]!["values"]!["items"]!;
        TypesOf(items).ShouldContain("null");
        TypesOf(items).ShouldContain("integer");
        items.AsObject().ContainsKey("oneOf").ShouldBeFalse();
    }

    [Fact]
    public async Task ASchemaTransformerOfTheApplicationGetsTheSchemaOfTheItem()
    {
        // Arrange & Act
        var schemas = await ReadSchemasAsync(
            host => host.MapPost("/fees", static () => new List<Money?>()),
            configureOpenApi: static options => options.AddSchemaTransformer(static (schema, context, _) =>
            {
                schema.Description = context.JsonTypeInfo.Type == typeof(Money?) ? "An amount of money." : schema.Description;

                return Task.CompletedTask;
            }));

        // Assert
        ((string?)schemas[Prefix + "Money"]!["description"]).ShouldBe("An amount of money.");
    }

    private static async Task<JsonObject> ReadSchemasAsync(
        Action<WebApplication> mapEndpoints,
        Action<JsonSerializerOptions>? configureJson = null,
        Action<OpenApiOptions>? configureOpenApi = null)
    {
        var document = await ReadDocumentAsync(mapEndpoints, configureJson, configureOpenApi);

        return document["components"]!["schemas"]!.AsObject();
    }

    private static async Task<JsonNode> ReadDocumentAsync(
        Action<WebApplication> mapEndpoints,
        Action<JsonSerializerOptions>? configureJson = null,
        Action<OpenApiOptions>? configureOpenApi = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenApiServices(DependencyInjection.DefaultDocumentName, options => configureOpenApi?.Invoke(options));
        builder.Services.Configure<JsonOptions>(options => configureJson?.Invoke(options.SerializerOptions));

        await using var app = builder.Build();
        mapEndpoints(app);
        app.MapOpenApiEndpoints();
        await app.StartAsync(CancellationToken);

        using var client = app.GetTestClient();
        var documentUri = new Uri($"/openapi/{DependencyInjection.DefaultDocumentName}.json", UriKind.Relative);

        return JsonNode.Parse(await client.GetStringAsync(documentUri, CancellationToken))!;
    }

    private static JsonNode JsonSchemaOf(JsonNode body) => body["content"]!["application/json"]!["schema"]!;

    private static string? NullableReferenceIn(JsonNode schema) =>
        ((string?)NullableSchemaIn(schema)["$ref"])?.Replace($"#/components/schemas/{Prefix}", string.Empty, StringComparison.Ordinal);

    private static JsonNode NullableSchemaIn(JsonNode schema)
    {
        var choices = schema["oneOf"]!.AsArray();
        choices.Count.ShouldBe(2);
        TypesOf(choices[0]!).ShouldBe(["null"]);

        return choices[1]!;
    }

    private static void ShouldBeANullableColor(JsonNode schema)
    {
        TypesOf(schema).ShouldBe(["null", "string"], ignoreOrder: true);
        schema["enum"]!.AsArray().Select(static value => (string?)value).ShouldBe(["Red", "Blue", null]);
    }

    private static string?[] TypesOf(JsonNode schema) => schema["type"] switch
    {
        JsonArray types => [.. types.Select(static type => (string?)type)],
        { } type => [(string?)type],
        null => [],
    };

    private static string?[] RequiredOf(JsonNode schema) => [.. schema["required"]!.AsArray().Select(static name => (string?)name)];

    private static JsonNode PropertiesOfCase(JsonObject schemas, string name) => schemas[Prefix + name]!["allOf"]![1]!["properties"]!;

    private static string? PartsIn(JsonNode list)
    {
        TypesOf(list).ShouldContain("array");

        return (string?)list["items"]!["$ref"];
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

    public sealed record Order(Color Color, Color? OtherColor, Size Size);

    public sealed record Paint(Color? Undercoat, Color Topcoat);

    public readonly record struct Wall(Color? Undercoat, Color Topcoat);

    public sealed record Room(Wall? Wall);

    public sealed record Price(decimal Amount, decimal? Discount, double Weight);

    public readonly record struct Money(decimal Amount, decimal? Tax, Color Color);

    public sealed record Invoice(Money? Total);

    public readonly record struct Terms(IReadOnlyList<decimal> Steps, IReadOnlyDictionary<string, decimal> Rates, Price Price, Money? Fee, Discount Discount);

    public sealed record Quote(Terms? Terms);

    public readonly record struct Branch(decimal Weight, IReadOnlyList<Branch?> Children);

    public readonly record struct Attempt(ProblemDetails? Problem);

    public sealed record Note(object Value, IReadOnlyList<object> Others);

    public sealed record Bill(
        IReadOnlyList<Money?> Fees,
        IReadOnlyDictionary<string, Money?> FeesByName,
        IReadOnlyList<Color?> Colors,
        IReadOnlyList<Size?> Sizes,
        IReadOnlyList<IReadOnlyList<Money?>> Rows,
        ImmutableArray<Money?>? Refunds,
        IReadOnlyList<Money> Totals);

    public sealed record Numbers(IReadOnlyList<int?> Values);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record FeesTooHigh(IReadOnlyList<Money?> Fees) : Error("Fees.TooHigh", "The fees are too high.", ErrorType.Conflict);

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record RefundRefused(Money? Before, Money After, int? Count, Color? Color, Color OtherColor, Size? Size, Price? Price)
        : Error("Refund.Refused", "The refund is refused.");

    [PublicError]
    [ErrorType(ErrorType.Conflict)]
    public sealed record InvoicesWrong(Invoice Invoice, IReadOnlyList<Invoice> Others, Paint? Paint) : Error("Invoices.Wrong", "The invoices are wrong.");

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Card), "card")]
    [JsonDerivedType(typeof(Cash), "cash")]
    public abstract record Payment
    {
        public sealed record Card(IReadOnlyList<Money?> Fees, IReadOnlyList<IReadOnlyList<Color?>> Rows) : Payment;

        public sealed record Cash(
            IReadOnlyList<Money?> Fees,
            IReadOnlyList<IReadOnlyList<Color?>> Rows,
            IReadOnlyDictionary<string, IReadOnlyList<Money?>> FeesByName) : Payment;
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Percentage), "percentage")]
    public abstract record Discount
    {
        public sealed record Percentage(decimal Value) : Discount;
    }

    public sealed record Part(string Name, decimal Price);

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Pallet), "pallet")]
    [JsonDerivedType(typeof(Box), "box")]
    [JsonDerivedType(typeof(Nested), "nested")]
    [JsonDerivedType(typeof(Empty), "empty")]
    public abstract record Package
    {
        public sealed record Pallet(
            IReadOnlyDictionary<string, IReadOnlyList<Part>> Stock,
            IReadOnlyDictionary<string, IReadOnlyList<Part>> Reserve,
            IReadOnlyList<IReadOnlyList<int>> Rows,
            IReadOnlyList<IReadOnlyList<int>> Columns) : Package;

        public sealed record Box(IReadOnlyList<Part> Parts) : Package;

        public sealed record Nested(IReadOnlyList<Nested> Same, IReadOnlyList<Package> Any, IReadOnlyList<Part>? Spares) : Package;

        public sealed record Empty : Package;
    }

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
