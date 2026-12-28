using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class SchemaNamesTests : BaseUnitTestCase
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly SchemaNames _names = new();

    public static TheoryData<Type, string> NestedTypes => new()
    {
        { typeof(PlaceOrder.Request), "SchemaNamesTestsPlaceOrderRequest" },
        { typeof(ReceivePayment.Request), "SchemaNamesTestsReceivePaymentRequest" },
        { typeof(PlaceOrder.State), "SchemaNamesTestsPlaceOrderState" },
        { typeof(PlaceOrder.State?), "SchemaNamesTestsPlaceOrderState" },
        { typeof(PlaceOrder.Amount?), "SchemaNamesTestsPlaceOrderAmount" },
        { typeof(Page<int>), "SchemaNamesTestsPageOfInt32" },
        { typeof(Page<PlaceOrder.Request>), "SchemaNamesTestsPageOfSchemaNamesTestsPlaceOrderRequest" },
        { typeof(Page<int>.Cursor), "SchemaNamesTestsPageCursorOfInt32" },
        { typeof(KeyValuePair<string, PlaceOrder.Request>), "KeyValuePairOfStringAndSchemaNamesTestsPlaceOrderRequest" },
        { typeof(KeyValuePair<string, PlaceOrder.Request[]>), "KeyValuePairOfStringAndArrayOfSchemaNamesTestsPlaceOrderRequest" },
        { typeof(KeyValuePair<string, PlaceOrder.State?>), "KeyValuePairOfStringAndSchemaNamesTestsPlaceOrderState" },
        { new { Item = new PlaceOrder.Request(1) }.GetType(), "AnonymousTypeOfSchemaNamesTestsPlaceOrderRequest" },
    };

    public static TheoryData<Type> OtherTypes =>
    [
        typeof(SameNames.LostData),
        typeof(DayOfWeek),
        typeof(DayOfWeek?),
        typeof(KeyValuePair<string, SameNames.LostData>),
        typeof(KeyValuePair<string, SameNames.LostData[]>),
        typeof(ProblemDetails),
        typeof(HttpValidationProblemDetails),
        typeof(IFormFile),
        typeof(Stream),
    ];

    public static TheoryData<Type> InlineTypes =>
    [
        typeof(int),
        typeof(string),
        typeof(Guid?),
        typeof(PlaceOrder.Request[]),
        typeof(List<PlaceOrder.Request>),
        typeof(Dictionary<string, PlaceOrder.Request>),
    ];

    [Theory]
    [MemberData(nameof(NestedTypes))]
    public void ANestedTypeGetsTheNamesOfTheTypesAroundIt(Type type, string expected)
    {
        // Act
        var name = NameOf(type);

        // Assert
        name.ShouldBe(expected);
    }

    [Theory]
    [MemberData(nameof(OtherTypes))]
    public void ATypeThatIsNotNestedKeepsTheDefaultName(Type type)
    {
        // Arrange
        var defaultName = OpenApiOptions.CreateDefaultSchemaReferenceId(Options.GetTypeInfo(type)).ShouldNotBeNull();

        // Act
        var name = NameOf(type);

        // Assert
        name.ShouldBe(defaultName);
    }

    [Theory]
    [MemberData(nameof(InlineTypes))]
    public void ATypeWithAnInlineSchemaGetsNoName(Type type)
    {
        // Act
        var name = NameOf(type);

        // Assert
        name.ShouldBeNull();
    }

    [Fact]
    public void ACaseThatIsNestedInItsPolymorphicTypeKeepsTheDefaultName()
    {
        // Act
        var union = NameOf(typeof(Delivery));
        var unionCase = NameOf(typeof(Delivery.Failed));
        var otherType = NameOf(typeof(Delivery.Note));

        // Assert
        union.ShouldBe("SchemaNamesTestsDelivery");
        unionCase.ShouldBe("Failed");
        otherType.ShouldBe("SchemaNamesTestsDeliveryNote");
    }

    [Fact]
    public void ANameThatAnotherTypeHasGetsANumber()
    {
        // Act
        var first = NameOf(typeof(SameNames.Orders.Address));
        var second = NameOf(typeof(SameNames.Customers.Address));

        // Assert
        first.ShouldBe("Address");
        second.ShouldBe("Address2");
    }

    [Fact]
    public void ATypeAlwaysGetsTheSameName()
    {
        // Arrange
        NameOf(typeof(SameNames.Orders.Address));
        var expected = NameOf(typeof(SameNames.Customers.Address));

        // Act
        var name = NameOf(typeof(SameNames.Customers.Address));

        // Assert
        name.ShouldBe(expected);
    }

    [Fact]
    public void TypesThatTheDefaultNameDoesNotTellApartGetTheirOwnNames()
    {
        // Act
        var value = NameOf(typeof(KeyValuePair<string, Guid>));
        var nullable = NameOf(typeof(KeyValuePair<string, Guid?>));

        // Assert
        value.ShouldBe("KeyValuePairOfstringAndGuid");
        nullable.ShouldBe("KeyValuePairOfstringAndGuid2");
    }

    [Fact]
    public void EveryJsonPatchDocumentSharesOneName()
    {
        // Act
        string?[] names =
        [
            NameOf(typeof(JsonPatchDocument<PlaceOrder.Request>)),
            NameOf(typeof(JsonPatchDocument<SameNames.LostData>)),
            NameOf(typeof(JsonPatchDocument)),
        ];

        // Assert
        names.ShouldAllBe(static name => name == "JsonPatchDocument");
    }

    private string? NameOf(Type type) => _names.NameOf(Options.GetTypeInfo(type));

    public sealed record Page<T>(T Item)
    {
        public sealed record Cursor(T Next);
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Failed), "failed")]
    public abstract record Delivery
    {
        public sealed record Failed(string Reason) : Delivery;

        public sealed record Note(string Text);
    }

    public static class PlaceOrder
    {
        public enum State
        {
            Open,
        }

        public readonly record struct Amount(decimal Value);

        public sealed record Request(int Lines);
    }

    public static class ReceivePayment
    {
        public sealed record Request(Guid OrderId);
    }
}
