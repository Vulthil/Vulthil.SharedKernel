using System.Net;
using System.Text.Json;
using Cases.Client;
using Vulthil.Results;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Http.Generator.Tests;

/// <summary>
/// Reads and writes the types with cases of <c>Cases.json</c> with the client that the generator makes when this project
/// builds.
/// </summary>
public sealed class GeneratedCasesTests : BaseUnitTestCase
{
    private readonly StubHandler _service = new();
    private readonly HttpClient _httpClient;

    public GeneratedCasesTests() => _httpClient = new HttpClient(_service) { BaseAddress = new Uri("https://cases.test") };

    private CasesClient Client => new(_httpClient);

    protected override async ValueTask DisposeAsyncCore()
    {
        _httpClient.Dispose();
        _service.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("""{"$type":"shelf","place":"top","money":{"amount":2.5}}""", typeof(IStockShelf))]
    [InlineData("""{"$type":"fees","$values":[{"amount":1.5},null]}""", typeof(IStockFeeCollection))]
    [InlineData("""{"$type":"fees","$values":[]}""", typeof(IStockFeeCollection))]
    public Task ATypeWithACaseThatIsAListIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetStockAsync, Client.SetStockAsync, json, type);

    [Theory]
    [InlineData("""{"reason":"lost"}""", typeof(Contact))]
    [InlineData("""{"$type":"member","name":"Ann","fee":{"amount":3.5}}""", typeof(ContactMember))]
    [InlineData("""{"$type":"guest","number":7}""", typeof(ContactGuest))]
    public Task ATypeWithACaseWithoutAValueIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetContactAsync, Client.SetContactAsync, json, type);

    [Theory]
    [InlineData("""{"title":"a","language":"da"}""", typeof(Note))]
    [InlineData("""{"title":"a","language":null}""", typeof(Note))]
    [InlineData("""{"$type":"link","title":"a","count":3}""", typeof(NoteLink))]
    [InlineData("""{"$type":"link","title":"a","count":null}""", typeof(NoteLink))]
    [InlineData("""{"$type":"tag","title":5}""", typeof(NoteTag))]
    public Task ATypeWithTwoCasesWithoutAValueIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetNoteAsync, Client.SetNoteAsync, json, type);

    [Theory]
    [InlineData("""{"text":"a"}""", typeof(IText))]
    [InlineData("""{"kind":"rich","text":"b","inner":{"text":"c"}}""", typeof(ITextRich))]
    [InlineData("""{"kind":"many","$values":[{"text":"a"},{"kind":"many","$values":[]},{"kind":"rich","text":"b","inner":null}]}""", typeof(ITextMany))]
    public Task ATypeThatContainsItselfIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetTextAsync, Client.SetTextAsync, json, type);

    [Theory]
    [InlineData("""{"plate":"AB 1","owner":null}""", typeof(Vehicle))]
    [InlineData("""{"$type":"truck","load":2,"plate":"AB 2","owner":"Ann"}""", typeof(VehicleTruck))]
    public Task ABaseTypeThatIsACaseItselfIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetVehicleAsync, Client.SetVehicleAsync, json, type);

    [Theory]
    [InlineData("""{"id":"7","weight":2}""", typeof(Parcel))]
    [InlineData("""{"$type":"box","id":"7","height":3}""", typeof(ParcelBox))]
    public Task ABaseTypeWithPropertiesOfItsOwnIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetParcelAsync, Client.SetParcelAsync, json, type);

    [Theory]
    [InlineData("""{"$type":1,"text":"a"}""", typeof(StepFirst))]
    [InlineData("""{"$type":2,"count":3}""", typeof(StepSecond))]
    [InlineData("""{"reason":"done"}""", typeof(Step))]
    public Task ATypeWithNumbersForItsCasesIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetStepAsync, Client.SetStepAsync, json, type);

    [Theory]
    [InlineData("""{"$type":1,"name":"Tom","friend":{"$type":-2,"age":3}}""", typeof(PetCat))]
    [InlineData("""{"$type":-2,"age":3}""", typeof(PetDog))]
    public Task ATypeWithOnlyNumbersForItsCasesIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetPetAsync, Client.SetPetAsync, json, type);

    [Theory]
    [InlineData("""{"$type":"a","text":"b"}""", typeof(IMixedText))]
    [InlineData("""{"$type":2,"count":1,"inner":[{"$type":"a","text":"b"},{"$type":2,"count":0,"inner":[]}]}""", typeof(IMixedCount))]
    [InlineData("""{"$type":"3","flag":true}""", typeof(IMixedFlag))]
    public Task ATypeWithNumbersAndTextsForItsCasesIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetMixedAsync, Client.SetMixedAsync, json, type);

    [Theory]
    [InlineData("""{"name":"a"}""", typeof(Boat))]
    [InlineData("""{"kind":"ship","masts":3,"name":"b"}""", typeof(BoatShip))]
    [InlineData("""{"kind":"fleet","boats":[{"name":"a"},{"kind":"ship","masts":3,"name":"b"}],"name":"c"}""", typeof(BoatFleet))]
    public Task ABaseTypeThatIsNotOneOfItsCasesIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetBoatAsync, Client.SetBoatAsync, json, type);

    [Theory]
    [InlineData("""{"name":"a"}""", typeof(Car))]
    [InlineData("""{"$type":1,"seats":2,"name":"b"}""", typeof(CarBus))]
    [InlineData("""{"$type":2,"line":"d","name":"c"}""", typeof(CarTram))]
    public Task ABaseTypeThatIsNotOneOfItsCasesCanHaveNumbersForThem(string json, Type type) => ReadAndWriteAsync(Client.GetCarAsync, Client.SetCarAsync, json, type);

    [Theory]
    [InlineData("""{"$type":1,"text":"a"}""", typeof(IVoteYes))]
    [InlineData("""{"$type":"1","text":"b"}""", typeof(IVoteNo))]
    public Task ATypeWithANumberAndATextWithTheSameCharactersIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetVoteAsync, Client.SetVoteAsync, json, type);

    [Theory]
    [InlineData("""{"a":1,"b":2}""", typeof(ILabels))]
    [InlineData("""{"$type":"fixed","text":"a"}""", typeof(ILabelsFixed))]
    public Task ATypeWithADictionaryWithoutAValueIsReadAndWritten(string json, Type type) => ReadAndWriteAsync(Client.GetLabelsAsync, Client.SetLabelsAsync, json, type);

    [Theory]
    [InlineData("""{"$type":"any"}""", typeof(IBagAny))]
    [InlineData("""{"$type":"any","a":1,"b":{"c":null},"d":["e"],"f":null}""", typeof(IBagAny))]
    [InlineData("""{"$type":"open","name":"a"}""", typeof(IBagOpen))]
    [InlineData("""{"$type":"open","name":"a","b":{"c":[1,null]},"d":null}""", typeof(IBagOpen))]
    public Task ACaseKeepsTheMembersThatHaveNoProperty(string json, Type type) => ReadAndWriteAsync(Client.GetBagAsync, Client.SetBagAsync, json, type);

    [Theory]
    [InlineData("""{"$type":"cat","name":"Tom","a":1}""", typeof(AnimalCat))]
    [InlineData("""{"$type":"dog","additionalProperties":2,"a":1}""", typeof(AnimalDog))]
    public Task ABaseTypeKeepsTheMembersThatHaveNoProperty(string json, Type type) => ReadAndWriteAsync(Client.GetAnimalAsync, Client.SetAnimalAsync, json, type);

    [Theory]
    [InlineData("""{"name":"a","additionalProperties":2}""")]
    [InlineData("""{"name":"a","additionalProperties":2,"b":{"c":null},"d":null}""")]
    public Task ATypeKeepsTheMembersThatHaveNoProperty(string json) => ReadAndWriteAsync(Client.GetExtraAsync, Client.SetExtraAsync, json, typeof(Extra));

    [Theory]
    [InlineData("""{"steps":3}""")]
    [InlineData("""{"why":"tired"}""")]
    public Task ATypeWithoutAnyValueForItsCasesIsReadAndWritten(string json) => ReadAndWriteAsync(Client.GetMoveAsync, Client.SetMoveAsync, json, typeof(Move));

    [Fact]
    public async Task AListHasItsValues()
    {
        // Arrange
        _service.Body = """{"$values":[{"amount":1.5},null],"$type":"fees"}""";

        // Act
        var result = await Client.GetStockAsync(CancellationToken);

        // Assert
        var fees = result.Value.ShouldBeOfType<IStockFeeCollection>();
        fees.Values.ShouldBe([new Money { Amount = 1.5m }, null]);
        fees.ShouldBe(fees.Values);
    }

    [Fact]
    public async Task AListCanBeMadeFromItsValues()
    {
        // Act
        await Client.SetStockAsync(new IStockFeeCollection { Values = [new Money { Amount = 1.5m }, null] }, CancellationToken);

        // Assert
        _service.RequestBody.ShouldBe("""{"$type":"fees","$values":[{"amount":1.5},null]}""");
    }

    [Fact]
    public async Task APublicErrorKeepsTheMembersThatHaveNoProperty()
    {
        // Arrange
        _service.StatusCode = HttpStatusCode.Conflict;
        _service.Body = """
            {
              "detail": "The bag is wrong.",
              "errorCodes": { "": ["Bag.Wrong"] },
              "errorData": { "$type": "BagWrong", "extra": { "name": "a", "additionalProperties": 2, "b": 3 }, "c": 4 }
            }
            """;

        // Act
        var outcome = await Client.DeleteBagAsync(CancellationToken);

        // Assert
        var error = outcome.Error.ShouldBeOfType<DeleteBagError.BagWrong>();
        error.AdditionalProperties!.ShouldHaveSingleItem().Value.GetInt32().ShouldBe(4);
        error.Extra.AdditionalProperties.ShouldBe(2);
        error.Extra.AdditionalProperties2!.ShouldHaveSingleItem().Value.GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task TheBaseRecordHasThePropertiesOfEachCaseWithoutAValue()
    {
        // Arrange
        _service.Body = """{"title":"a","count":3}""";

        // Act
        var result = await Client.GetNoteAsync(CancellationToken);

        // Assert
        result.Value.ShouldBe(new Note { Title = "a", Count = 3 });
    }

    [Fact]
    public async Task ACaseAndItsBaseRecordHaveTheSameValueForAPropertyWithTheSameType()
    {
        // Arrange
        _service.Body = """{"$type":"link","title":"a","count":3}""";

        // Act
        var result = await Client.GetNoteAsync(CancellationToken);

        // Assert
        result.Value.Title.ShouldBe("a");
        string title = result.Value.ShouldBeOfType<NoteLink>().Title;
        title.ShouldBe("a");
    }

    [Fact]
    public async Task ACaseKeepsItsOwnTypeForAPropertyOfTheBaseRecord()
    {
        // Arrange
        _service.Body = """{"$type":"tag","title":5}""";

        // Act
        var result = await Client.GetNoteAsync(CancellationToken);

        // Assert
        result.Value.Title.ShouldBeNull();
        int title = result.Value.ShouldBeOfType<NoteTag>().Title;
        title.ShouldBe(5);
    }

    [Theory]
    [InlineData("""{"owner":"Ann"}""")]
    [InlineData("""{"$type":"truck","load":2,"owner":"Ann"}""")]
    public async Task APropertyOfEveryCaseStaysRequired(string json)
    {
        // Arrange
        _service.Body = json;

        // Act
        var result = await Client.GetVehicleAsync(CancellationToken);

        // Assert
        result.Error.Code.ShouldBe(HttpErrors.InvalidBodyCode);
    }

    [Fact]
    public async Task AnUnknownCaseOfABaseTypeIsTheBaseType()
    {
        // Arrange
        _service.Body = """{"kind":"raft","name":"a","logs":4}""";

        // Act
        var result = await Client.GetBoatAsync(CancellationToken);

        // Assert
        result.Value.ShouldBeOfType<Boat>().Name.ShouldBe("a");
    }

    [Fact]
    public async Task APropertyOfTheBaseTypeItselfStaysRequired()
    {
        // Arrange
        _service.Body = """{"$type":"box","height":3}""";

        // Act
        var result = await Client.GetParcelAsync(CancellationToken);

        // Assert
        result.Error.Code.ShouldBe(HttpErrors.InvalidBodyCode);
    }

    private async Task ReadAndWriteAsync<T>(
        Func<CancellationToken, Task<Result<T>>> read,
        Func<T, CancellationToken, Task<Result>> write,
        string json,
        Type type)
        where T : notnull
    {
        // Arrange
        _service.Body = json;

        // Act
        var result = await read(CancellationToken);
        var value = result.Value;
        await write(value, CancellationToken);

        // Assert
        value.ShouldBeOfType(type);
        JsonElement.DeepEquals(JsonElement.Parse(_service.RequestBody!), JsonElement.Parse(json)).ShouldBeTrue($"the client sent {_service.RequestBody}");
    }
}
