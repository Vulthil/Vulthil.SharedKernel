using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Http.Generator.Tests;

/// <summary>
/// Runs the generator on small documents, for the forms that a client cannot have and for names that C# does not allow.
/// </summary>
public sealed class OpenApiClientGeneratorTests : BaseUnitTestCase
{
    private static readonly ImmutableArray<MetadataReference> _references =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(static path => MetadataReference.CreateFromFile(path))];

    private static readonly KeyValuePair<string, ReportDiagnostic>[] _hiddenByTheSdk =
        [new("CS1701", ReportDiagnostic.Suppress), new("CS1702", ReportDiagnostic.Suppress)];

    [Theory]
    [InlineData("", "the JSON ends too early")]
    [InlineData("""{ "openapi": "3.1.1", }""", "the character '}' on line 1 is not valid JSON")]
    [InlineData("{\n  openapi: 3.1.1\n}", "the character 'o' on line 2 is not valid JSON")]
    [InlineData("""{ "swagger": "2.0", "paths": {} }""", "it is not an OpenAPI 3 document")]
    [InlineData("[]", "it is not an OpenAPI 3 document")]
    public void AFileThatIsNotAnOpenApiDocumentIsAnError(string document, string reason)
    {
        // Act
        var run = Run(document);

        // Assert
        var diagnostic = run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VSKHTTP001");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage(null).ShouldBe($"Cannot read the OpenAPI document 'Test.json': {reason}");
    }

    [Theory]
    [InlineData("""{ "requestBody": { "content": { "multipart/form-data": { "schema": { "type": "object" } } } }, "responses": {} }""", "the request has a body that is not JSON")]
    [InlineData("""{ "responses": { "200": { "content": { "application/octet-stream": {} } } } }""", "the answer is not JSON")]
    [InlineData("""{ "responses": { "200": { "content": { "image/png": { "schema": { "type": "string", "format": "binary" } } } } } }""", "the answer is not JSON")]
    [InlineData("""{ "responses": { "200": { "content": { "*/*": { "schema": { "type": "string" } } } } } }""", "the answer is not JSON")]
    [InlineData("""{ "responses": { "200": { "content": { "application/json": { "schema": { "type": "string" } } } }, "204": {} } }""", "its successful answers have different bodies")]
    [InlineData("""{ "parameters": [{ "name": "session", "in": "cookie", "schema": { "type": "string" } }], "responses": {} }""", "the parameter 'session' is in the cookie")]
    [InlineData("""{ "parameters": [{ "name": "filter", "in": "query", "schema": { "type": "object" } }], "responses": {} }""", "the parameter 'filter' is not a simple value")]
    [InlineData("""{ "parameters": [{ "name": "ids", "in": "query", "explode": false, "schema": { "type": "array", "items": { "type": "string" } } }], "responses": {} }""", "the parameter 'ids' is not a simple value")]
    [InlineData("""{ "parameters": [{ "name": "ids", "in": "header", "schema": { "type": "array", "items": { "type": "string" } } }], "responses": {} }""", "the parameter 'ids' is not a simple value")]
    [InlineData("""{ "parameters": [{ "name": "filter", "in": "query", "content": {} }], "responses": {} }""", "the parameter 'filter' has no schema")]
    [InlineData("""{ "parameters": [{ "$ref": "#/components/parameters/Page" }], "responses": {} }""", "the document has no '#/components/parameters/Page'")]
    public void AnEndpointThatAClientCannotCallIsAnError(string operation, string reason)
    {
        // Act
        var run = Run(DocumentWith(operation));

        // Assert
        var diagnostic = run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VSKHTTP002");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage(null).ShouldBe($"The Test client has no method for 'POST /things', because {reason}. To leave it out, add VSKHTTP002 to NoWarn. A partial class 'ThingsClient' can have your own method.");
    }

    [Fact]
    public void APathWithAnUnknownPartIsAnError()
    {
        // Act
        var run = Run("""{ "openapi": "3.0.3", "paths": { "/things/{id}": { "get": { "tags": ["Things"], "responses": {} } } } }""");

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldContain("because the document does not describe the 'id' in the path.");
    }

    [Fact]
    public void TheOtherEndpointsStillHaveAMethod()
    {
        // Arrange
        const string Document = """
            {
              "openapi": "3.0.3",
              "paths": {
                "/things": {
                  "get": { "tags": ["Things"], "operationId": "GetThings", "responses": {} },
                  "post": { "tags": ["Things"], "operationId": "UploadThings", "requestBody": { "content": { "text/csv": {} } }, "responses": {} }
                }
              }
            }
            """;

        // Act
        var run = Run(Document);

        // Assert
        run.Code.ShouldContain("GetThingsAsync(");
        run.Code.ShouldNotContain("UploadThingsAsync(");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "200": { "content": { "*/*": { "schema": { "type": "string", "format": "binary" } } } } }""", "Result")]
    [InlineData("""{ "200": { "content": { "*/*": { "schema": { "$ref": "#/components/schemas/Photo" } } } }, "204": {} }""", "Result")]
    [InlineData("""{ "200": { "content": { "*/*": { "schema": { "type": "string", "format": "binary" } } } }, "206": { "content": { "*/*": { "schema": { "type": "string", "format": "binary" } } } } }""", "Result")]
    [InlineData("""{ "200": { "content": { "*/*": { "schema": { "type": "string", "format": "binary" } }, "image/png": { "schema": { "$ref": "#/components/schemas/Photo" } } } } }""", "Result")]
    [InlineData("""{ "200": { "content": { "*/*": { "schema": { "type": "string", "format": "binary" } }, "application/json": { "schema": { "type": "boolean" } } } } }""", "Result<bool>")]
    public void AMethodThatDoesNotReturnTheFileOfItsEndpointIsAWarning(string responses, string result)
    {
        // Act
        var run = Run(DocumentWith($$"""{ "responses": {{responses}} }""", """{ "Photo": { "type": "string", "format": "binary" } }"""));

        // Assert
        var diagnostic = run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VSKHTTP004");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(null).ShouldBe("The Test client method for 'POST /things' does not return the file that the endpoint answers with. A partial class of the client can have your own method that reads it.");
        run.Code.ShouldContain($"Task<global::Vulthil.Results.{result}> PostAsync(");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "oneOf": [{ "type": "string" }, { "type": "integer" }] }""", "ThingValue", "the schema is a choice without a discriminator")]
    [InlineData("""{ "type": ["string", "integer"] }""", "ThingValue", "the schema has more than one type")]
    [InlineData("""{ "type": "string", "format": "binary" }""", "ThingValue", "the schema is a file")]
    [InlineData("""{ "$ref": "#/components/schemas/Missing" }""", "ThingValue", "the document has no '#/components/schemas/Missing'")]
    public void AValueWithoutATypeIsAWarningAndPlainJson(string schema, string value, string reason)
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Thing" } } } } } }""",
            $$"""{ "Thing": { "type": "object", "properties": { "value": {{schema}} } } }"""));

        // Assert
        var diagnostic = run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VSKHTTP003");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(null).ShouldBe($"The Test client cannot describe '{value}' completely, because {reason}");
        run.Code.ShouldContain("public global::System.Text.Json.JsonElement? Value { get; init; }");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "type": "integer", "format": "int32" }""", "int?")]
    [InlineData("""{ "type": "integer" }""", "long?")]
    [InlineData("""{ "type": "number", "format": "decimal" }""", "decimal?")]
    [InlineData("""{ "type": "number" }""", "double?")]
    [InlineData("""{ "type": "string", "format": "date" }""", "global::System.DateOnly?")]
    [InlineData("""{ "type": "string", "format": "time" }""", "global::System.TimeOnly?")]
    [InlineData("""{ "type": "string", "format": "uri" }""", "global::System.Uri?")]
    [InlineData("""{ "type": "string", "format": "byte" }""", "byte[]?")]
    [InlineData("""{ "type": "string", "format": "email" }""", "string?")]
    [InlineData("""{ "const": "fixed" }""", "string?")]
    [InlineData("""{}""", "global::System.Text.Json.JsonElement?")]
    [InlineData("""{ "type": "object" }""", "global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Text.Json.JsonElement>?")]
    [InlineData("""{ "type": "object", "additionalProperties": { "type": "array", "items": { "type": "boolean" } } }""", "global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Collections.Generic.IReadOnlyList<bool>>?")]
    [InlineData("""{ "type": "array", "items": { "type": ["integer", "null"], "format": "int64" } }""", "global::System.Collections.Generic.IReadOnlyList<long?>?")]
    [InlineData("""{ "type": "array", "items": { "oneOf": [{ "type": "null" }, { "$ref": "#/components/schemas/Color" }] } }""", "global::System.Collections.Generic.IReadOnlyList<Color?>?")]
    [InlineData("""{ "type": "array", "items": { "oneOf": [{ "type": "null" }, { "$ref": "#/components/schemas/Thing" }] } }""", "global::System.Collections.Generic.IReadOnlyList<Thing?>?")]
    [InlineData("""{ "type": "object", "additionalProperties": { "oneOf": [{ "type": "null" }, { "$ref": "#/components/schemas/Thing" }] } }""", "global::System.Collections.Generic.IReadOnlyDictionary<string, Thing?>?")]
    [InlineData("""{ "anyOf": [{ "type": "string", "format": "uuid" }, { "type": "null" }] }""", "global::System.Guid?")]
    [InlineData("""{ "allOf": [{ "$ref": "#/components/schemas/Color" }], "nullable": true, "description": "The color." }""", "Color?")]
    [InlineData("""{ "enum": ["small", "large", null] }""", "ThingValue?")]
    [InlineData("""{ "type": "object", "properties": { "deep": { "type": "string" } } }""", "ThingValue?")]
    [InlineData("""{ "$ref": "#/components/schemas/Alias" }""", "bool?")]
    [InlineData("""{ "$ref": "#/components/schemas/Thing" }""", "Thing?")]
    public void ASchemaHasItsCSharpType(string schema, string type)
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Thing" } } } } } }""",
            $$"""{ "Thing": { "type": "object", "properties": { "value": {{schema}} } }, "Color": { "type": "string", "enum": ["red"] }, "Alias": { "$ref": "#/components/schemas/Flag" }, "Flag": { "type": "boolean" } }"""));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain($"public {type} Value {{ get; init; }}");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("Accept")]
    [InlineData("content-type")]
    [InlineData("Authorization")]
    public void AHeaderThatADocumentCannotDescribeIsNotAParameter(string header)
    {
        // Act
        var run = Run(DocumentWith($$"""{ "parameters": [{ "name": "{{header}}", "in": "header", "schema": { "type": "string" } }], "responses": {} }"""));

        // Assert
        run.Code.ShouldContain("PostAsync(global::System.Threading.CancellationToken cancellationToken = default)");
    }

    [Fact]
    public void AnAnswerThatCanBeNullHasATypeWithoutNull()
    {
        // Act
        var run = Run(DocumentWith(
            """
            {
              "responses": {
                "200": { "content": { "application/json": { "schema": { "type": ["null", "string"] } } } },
                "202": { "content": { "application/json": { "schema": { "type": "string" } } } }
              }
            }
            """));

        // Assert
        run.Code.ShouldContain("Task<global::Vulthil.Results.Result<string>> PostAsync(");
        run.ShouldCompile();
    }

    [Fact]
    public void ARecordHasThePropertiesOfTheSchemasThatItExtends()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Dog" } } } } } }""",
            """
            {
              "Animal": { "type": "object", "required": ["name"], "properties": { "name": { "type": "string" } } },
              "Dog": { "allOf": [{ "$ref": "#/components/schemas/Animal" }], "properties": { "barks": { "type": "boolean" } }, "additionalProperties": true }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("public sealed partial record Dog\n");
        run.Code.ShouldContain("public required string Name { get; init; }");
        run.Code.ShouldContain("public bool? Barks { get; init; }");
        run.Code.ShouldContain("IDictionary<string, global::System.Text.Json.JsonElement>? AdditionalProperties { get; init; }");
        run.ShouldCompile();
    }

    [Fact]
    public void TheOtherMembersOfABaseRecordHaveANameThatNoCaseUses()
    {
        // Act
        var run = Run(DocumentWithPet(
            """
            {
              "Pet": { "properties": { "$type": { "type": "string" } }, "additionalProperties": {}, "discriminator": { "propertyName": "$type", "mapping": { "cat": "#/components/schemas/Cat" } } },
              "Cat": { "allOf": [{ "$ref": "#/components/schemas/Pet" }, { "properties": { "additionalProperties": { "type": "string" } }, "additionalProperties": {} }] }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.CodeOf("Pet").ShouldContain("IDictionary<string, global::System.Text.Json.JsonElement>? AdditionalProperties2 { get; init; }");
        run.CodeOf("Cat").ShouldContain("public string? AdditionalProperties { get; init; }");
        run.CodeOf("Cat").ShouldNotContain("JsonExtensionData");
        run.ShouldCompile();
    }

    [Fact]
    public void ADiscriminatorWithoutAMappingUsesTheNamesOfTheSchemas()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Pet" } } } } } }""",
            """
            {
              "Pet": { "oneOf": [{ "$ref": "#/components/schemas/Cat" }, { "$ref": "#/components/schemas/Dog" }], "discriminator": { "propertyName": "species" } },
              "Cat": { "type": "object", "required": ["species"], "properties": { "species": { "type": "string" }, "lives": { "type": "integer" } } },
              "Dog": { "type": "object", "required": ["species"], "properties": { "species": { "type": "string" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("""JsonDerivedType(typeof(Cat), "Cat")""");
        run.Code.ShouldContain("public sealed partial record Dog : Pet");
        run.Code.ShouldNotContain("Species {");
        run.ShouldCompile();
    }

    [Fact]
    public void ACaseOfTwoChoicesIsAWarning()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "type": "object", "properties": { "a": { "$ref": "#/components/schemas/Pet" }, "b": { "$ref": "#/components/schemas/Animal" } } } } } } } }""",
            """
            {
              "Pet": { "oneOf": [{ "$ref": "#/components/schemas/Cat" }], "discriminator": { "propertyName": "kind" } },
              "Animal": { "oneOf": [{ "$ref": "#/components/schemas/Cat" }], "discriminator": { "propertyName": "kind" } },
              "Cat": { "type": "object", "properties": { "kind": { "type": "string" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldBe("The Test client cannot describe 'AnimalCat' completely, because it is a case of 'Pet' already, and a record can have only one base");
        run.ShouldCompile();
    }

    [Fact]
    public void NamesThatCSharpDoesNotAllowGetAnotherName()
    {
        // Act
        var run = Run("""
            {
              "openapi": "3.1.1",
              "paths": {
                "/{class}/{query}/{message}": {
                  "get": {
                    "tags": ["Task"],
                    "operationId": "task-client",
                    "parameters": [
                      { "name": "class", "in": "path", "required": true, "schema": { "type": "string" } },
                      { "name": "query", "in": "path", "required": true, "schema": { "type": "string" } },
                      { "name": "message", "in": "path", "required": true, "schema": { "$ref": "#/components/schemas/2 colors" } },
                      { "name": "\"x\"", "in": "query", "schema": { "type": "string" } },
                      { "name": "Accept", "in": "header", "schema": { "type": "string" } }
                    ],
                    "responses": { "200": { "content": { "application/json; charset=utf-8": { "schema": { "$ref": "#/components/schemas/Task" } } } } }
                  },
                  "delete": {
                    "tags": ["Task"],
                    "operationId": "TaskClientAsync",
                    "parameters": [
                      { "name": "class", "in": "path", "schema": { "type": "string" } },
                      { "name": "query", "in": "path", "schema": { "type": "string" } },
                      { "name": "message", "in": "path", "schema": { "type": "string" } }
                    ],
                    "responses": {
                      "204": {},
                      "409": {
                        "content": {
                          "application/problem+json": {
                            "schema": {
                              "properties": {
                                "errorData": {
                                  "discriminator": {
                                    "propertyName": "$type",
                                    "mapping": {
                                      "TaskClientError": "#/components/schemas/Data",
                                      "Other": "#/components/schemas/Data",
                                      "Conflict": "#/components/schemas/Data",
                                      "Generic`1": "#/components/schemas/Data"
                                    }
                                  }
                                }
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                },
                "/plain": { "get": { "deprecated": true, "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/OpenApiQuery" } } } } } } }
              },
              "components": {
                "schemas": {
                  "2 colors": { "enum": ["red", "Red", "", "1", "light-blue"] },
                  "Data": { "type": "object", "properties": { "$type": { "type": "string" }, "conflict": { "type": "string" }, "clone": { "type": "string" } } },
                  "OpenApiQuery": { "type": "object", "properties": { "uri": { "$ref": "#/components/schemas/Uri" }, "String": { "$ref": "#/components/schemas/String" } } },
                  "String": { "type": "object", "properties": { "string": { "type": "string" }, "String": { "type": "string" } } },
                  "Task": { "type": "object", "properties": { "task": { "type": "string" }, "Clone": { "type": "string" }, "equalityContract": { "type": "string" }, "a-b": { "type": "string" }, "a_b": { "type": "string" }, "1": { "type": "string" }, "\"": { "type": "string" } } },
                  "Uri": { "type": "object", "properties": { "system": { "$ref": "#/components/schemas/System" } } },
                  "System": { "type": "object", "properties": { "vulthil": { "type": "string" } } }
                }
              }
            }
            """, clientNamespace: "My-App.class.2nd");

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("namespace My_App.@class._2nd;");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "discriminator": { "propertyName": "kind", "mapping": { "a": "#/components/schemas/A", "b": "#/components/schemas/B" } }""")]
    public void SchemasThatExtendEachOtherDoNotStopTheCompiler(string discriminator)
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/A" } } } } } }""",
            $$"""
            {
              "A": { "allOf": [{ "$ref": "#/components/schemas/B" }], "properties": { "a": {} }{{discriminator}} },
              "B": { "allOf": [{ "$ref": "#/components/schemas/A" }], "properties": { "b": {} }{{discriminator}} }
            }
            """));

        // Assert
        run.ShouldCompile();
    }

    [Fact]
    public void AMappingCanLeaveOutTheCasesThatUseTheNamesOfTheirSchemas()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Pet" } } } } } }""",
            """
            {
              "Pet": { "oneOf": [{ "$ref": "#/components/schemas/Cat" }, { "$ref": "#/components/schemas/Dog" }], "discriminator": { "propertyName": "kind", "mapping": { "cat": "#/components/schemas/Cat" } } },
              "Cat": { "type": "object", "required": ["kind"], "properties": { "kind": { "type": "string" } } },
              "Dog": { "type": "object", "required": ["kind", "barks"], "properties": { "kind": { "type": "string" }, "barks": { "type": "boolean" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("""JsonDerivedType(typeof(Cat), "cat")""");
        run.Code.ShouldContain("""JsonDerivedType(typeof(Dog), "Dog")""");
        run.Code.ShouldContain("public sealed partial record Dog : Pet");
        run.ShouldCompile();
    }

    [Fact]
    public void AChoiceWithoutANameIsAWarning()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Pet" } } } } } }""",
            """{ "Pet": { "oneOf": [{ "properties": { "kind": { "type": "string" }, "barks": { "type": "boolean" } } }], "discriminator": { "propertyName": "kind" } } }"""));

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldBe("The Test client cannot describe 'Pet' completely, because one of its choices has no name in the document");
        run.Code.ShouldNotContain("Barks");
        run.ShouldCompile();
    }

    [Fact]
    public void ARecordFindsItsBaseBehindAnotherSchema()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Puppy" } } } } } }""",
            """
            {
              "Pet": { "properties": { "kind": { "type": "string" }, "name": { "type": "string" } }, "discriminator": { "propertyName": "kind", "mapping": {} } },
              "Dog": { "allOf": [{ "$ref": "#/components/schemas/Pet" }], "properties": { "barks": { "type": "boolean" } } },
              "Puppy": { "allOf": [{ "$ref": "#/components/schemas/Dog" }], "properties": { "weeks": { "type": "integer" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("public sealed partial record Puppy : Pet");
        run.Code.ShouldContain("public bool? Barks");
        run.ShouldCompile();
    }

    [Fact]
    public void ARecordWithTwoBasesIsAWarning()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Cat" } } } } } }""",
            """
            {
              "Pet": { "properties": { "name": { "type": "string" } }, "discriminator": { "propertyName": "kind" } },
              "Animal": { "properties": { "legs": { "type": "integer" } }, "discriminator": { "propertyName": "kind" } },
              "Cat": { "allOf": [{ "$ref": "#/components/schemas/Pet" }, { "$ref": "#/components/schemas/Animal" }] }
            }
            """));

        // Assert
        run.Diagnostics.ShouldContain(static diagnostic => diagnostic.GetMessage(null) == "The Test client cannot describe 'Cat' completely, because it extends 2 base records, and a record can have only one");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "type": "array", "items": { "$ref": "#/components/schemas/Loop" } }""")]
    [InlineData("""{ "$ref": "#/components/schemas/Loop" }""")]
    [InlineData("""{ "allOf": [{ "$ref": "#/components/schemas/Loop" }] }""")]
    public void ASchemaThatOnlyContainsItselfIsAWarning(string loop)
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Loop" } } } } } }""",
            $$"""{ "Loop": {{loop}} }"""));

        // Assert
        run.Diagnostics.ShouldNotBeEmpty();
        run.Diagnostics.ShouldAllBe(static diagnostic => diagnostic.Id == "VSKHTTP003");
        run.ShouldCompile();
    }

    [Fact]
    public void ACaseWithTwoNamesIsAWarning()
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Pet" } } } } } }""",
            """
            {
              "Pet": { "discriminator": { "propertyName": "kind", "mapping": { "cat": "Cat", "kitty": "Cat" } } },
              "Cat": { "type": "object", "properties": { "kind": { "type": "string" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldBe("The Test client cannot describe 'PetKitty' completely, because it is the same record as 'cat', and a record can have only one name in a choice");
        run.Code.ShouldNotContain("\"kitty\"");
        run.ShouldCompile();
    }

    [Fact]
    public void APropertyOfACaseWithoutAValueIsRequiredOnlyWhenEveryCaseHasIt()
    {
        // Act
        var run = Run(DocumentWithPet(
            """
            {
              "Pet": { "anyOf": [{ "$ref": "#/components/schemas/PetBase" }, { "$ref": "#/components/schemas/Cat" }, { "$ref": "#/components/schemas/Dog" }], "discriminator": { "propertyName": "$type", "mapping": { "cat": "#/components/schemas/Cat", "dog": "#/components/schemas/Dog" } } },
              "PetBase": { "required": ["name", "age", "owner"], "properties": { "name": { "type": "string" }, "age": { "type": "integer" }, "owner": { "type": "string" } } },
              "Cat": { "required": ["$type", "name", "age", "owner"], "properties": { "$type": { "type": "string" }, "name": { "type": "string" }, "age": { "type": "integer" }, "owner": { "type": ["null", "string"] } } },
              "Dog": { "required": ["$type", "name", "owner"], "properties": { "$type": { "type": "string" }, "name": { "type": "string" }, "owner": { "type": "string" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.CodeOf("Pet").ShouldContain("public required string Name { get; init; }");
        run.CodeOf("Pet").ShouldContain("public long? Age { get; init; }");
        run.CodeOf("Pet").ShouldContain("public string? Owner { get; init; }");
        run.CodeOf("Cat").ShouldContain("public new required long Age { get => base.Age ?? default!; init => base.Age = value; }");
        run.CodeOf("Cat").ShouldNotContain(" Name ");
        run.CodeOf("Dog").ShouldNotContain(" Age ");
        run.ShouldCompile();
    }

    [Fact]
    public void ACaseWithoutAValueKeepsTheTypeOfASchemaWithoutAName()
    {
        // Act
        var run = Run(DocumentWithPet(
            """
            {
              "Pet": { "anyOf": [{ "$ref": "#/components/schemas/PetBase" }, { "$ref": "#/components/schemas/Cat" }], "discriminator": { "propertyName": "$type", "mapping": { "cat": "#/components/schemas/Cat" } } },
              "PetBase": { "required": ["size"], "properties": { "size": { "type": "string", "enum": ["small", "large"] } } },
              "Cat": { "required": ["$type", "size"], "properties": { "$type": { "type": "string" }, "size": { "type": "string", "enum": ["small", "large"] } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.CodeOf("Pet").ShouldContain("public required PetSize Size { get; init; }");
        run.CodeOf("Cat").ShouldNotContain(" Size ");
        run.ShouldCompile();
    }

    [Fact]
    public void CasesWithoutAValueThatHaveOnePropertyWithTwoTypesAreAWarning()
    {
        // Act
        var run = Run(DocumentWithPet(
            """
            {
              "Pet": { "anyOf": [{ "$ref": "#/components/schemas/Cat" }, { "$ref": "#/components/schemas/Dog" }, { "$ref": "#/components/schemas/Bird" }], "discriminator": { "propertyName": "$type", "mapping": { "bird": "#/components/schemas/Bird" } } },
              "Cat": { "required": ["tag"], "properties": { "tag": { "type": "string" } } },
              "Dog": { "required": ["tag"], "properties": { "tag": { "type": "integer" } } },
              "Bird": { "required": ["$type", "tag"], "properties": { "$type": { "type": "string" }, "tag": { "type": "string" } } }
            }
            """));

        // Assert
        var diagnostic = run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("VSKHTTP003");
        diagnostic.GetMessage(null).ShouldBe("The Test client cannot describe 'PetTag' completely, because the cases without a '$type' have different types for it");
        run.CodeOf("Pet").ShouldContain("public global::System.Text.Json.JsonElement? Tag { get; init; }");
        run.CodeOf("Bird").ShouldContain("public new required string Tag { get; init; }");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("Cat", """{ "required": ["$type"], "properties": { "$type": { "enum": ["cat"] } } }""")]
    [InlineData("PetCat", """{ "required": ["$type"], "properties": { "$type": { "enum": ["dog"] } } }""")]
    [InlineData("PetCat", """{ "required": ["$type"], "properties": { "$type": { "enum": ["cat", "kitty"] } } }""")]
    [InlineData("PetCat", """{ "required": ["$type"], "properties": { "$type": { "enum": [1.5] } } }""")]
    [InlineData("PetCat", """{ "properties": { "$type": { "enum": ["cat"] } } }""")]
    public void AChoiceWithoutAClearValueForEachCaseIsAWarning(string caseName, string caseSchema)
    {
        // Act
        var run = Run(DocumentWithPet(
            $$"""
            {
              "Pet": { "anyOf": [{ "$ref": "#/components/schemas/PetDog" }, { "$ref": "#/components/schemas/{{caseName}}" }] },
              "PetDog": { "required": ["$type"], "properties": { "$type": { "enum": ["dog"] } } },
              "{{caseName}}": {{caseSchema}}
            }
            """));

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldBe("The Test client cannot describe 'Pet' completely, because the schema is a choice without a discriminator");
        run.ShouldCompile();
    }

    [Fact]
    public void AListWithoutAValueIsAWarning()
    {
        // Act
        var run = Run(DocumentWithPet(
            """
            {
              "Pet": { "anyOf": [{ "type": "array", "items": { "type": "integer" } }, { "$ref": "#/components/schemas/Cat" }], "discriminator": { "propertyName": "$type", "mapping": { "cat": "#/components/schemas/Cat" } } },
              "Cat": { "properties": { "$type": { "type": "string" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldBe("The Test client cannot describe 'Pet' completely, because one of its cases is not an object, so its JSON has no '$type'");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "$type": { "type": "string" }, "$id": { "type": "string" } }""", "$id")]
    [InlineData("""{ "$type": { "type": "string" }, "$values": { "type": "array", "items": { "type": "string" } }, "total": { "type": "integer" } }""", "$values")]
    [InlineData("""{ "$type": { "type": "string" }, "$values": { "type": "string" } }""", "$values")]
    public void ANameThatTheSerializerKeepsForItselfIsAWarning(string properties, string name)
    {
        // Act
        var run = Run(DocumentWithPet(
            $$"""
            {
              "Pet": { "properties": { "$type": { "type": "string" } }, "discriminator": { "propertyName": "$type", "mapping": { "cat": "#/components/schemas/Cat" } } },
              "Cat": { "properties": {{properties}} }
            }
            """));

        // Assert
        run.Diagnostics.ShouldHaveSingleItem().GetMessage(null).ShouldBe($"The Test client cannot describe 'Cat' completely, because System.Text.Json cannot read its member '{name}': in a type with cases, it keeps the names that start with '$' for itself");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "type": "object", "discriminator": { "propertyName": "$type" } }""")]
    [InlineData("""{ "type": "object", "discriminator": { "propertyName": "$type", "mapping": { "cat": "#/components/schemas/Pet" } } }""")]
    public void ABaseTypeWithoutMembersKeepsWhatTheJsonHas(string pet)
    {
        // Act
        var run = Run(DocumentWithPet($$"""{ "Pet": {{pet}} }"""));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.CodeOf("Pet").ShouldContain("IDictionary<string, global::System.Text.Json.JsonElement>? AdditionalProperties { get; init; }");
        run.Code.ShouldNotContain("JsonPolymorphic");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("""{ "type": "integer" }""", "1")]
    [InlineData("""{ "type": ["integer", "string"] }""", "1")]
    [InlineData("""{ "type": ["integer", "string"], "enum": [1, "a"] }""", "1")]
    [InlineData("""{ "enum": [1, "a"] }""", "1")]
    [InlineData("""{ "type": ["integer", "string"], "enum": ["1", 2] }""", "\"1\"")]
    [InlineData("""{ "type": "string" }""", "\"1\"")]
    public void AValueOfTheDiscriminatorIsANumberWhenTheSchemaSaysSo(string discriminator, string value)
    {
        // Act
        var run = Run(DocumentWithPet(
            $$"""
            {
              "Pet": { "properties": { "$type": {{discriminator}} }, "discriminator": { "propertyName": "$type", "mapping": { "1": "#/components/schemas/Cat" } } },
              "Cat": { "allOf": [{ "$ref": "#/components/schemas/Pet" }, { "properties": { "name": { "type": "string" } } }] }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain($"JsonDerivedType(typeof(Cat), {value})");
        run.ShouldCompile();
    }

    [Fact]
    public void ADiscriminatorWithoutCasesIsAPropertyLikeAnyOther()
    {
        // Act
        var run = Run(DocumentWithPet(
            """{ "Pet": { "required": ["kind"], "properties": { "kind": { "type": "string" } }, "discriminator": { "propertyName": "kind" } } }"""));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.CodeOf("Pet").ShouldContain("public required string Kind { get; init; }");
        run.Code.ShouldNotContain("JsonPolymorphic");
        run.ShouldCompile();
    }

    [Fact]
    public void ABaseTypeThatIsItsOnlyCaseIsNotSealed()
    {
        // Act
        var run = Run(DocumentWithPet(
            """{ "Pet": { "properties": { "kind": { "type": "string" }, "name": { "type": "string" } }, "discriminator": { "propertyName": "kind", "mapping": { "pet": "#/components/schemas/Pet" } } } }"""));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("""JsonDerivedType(typeof(Pet), "pet")""");
        run.Code.ShouldContain("public partial record Pet\n");
        run.ShouldCompile();
    }

    [Fact]
    public void ACaseCanHaveTheNameOfAPropertyThatItDefinesAgain()
    {
        // Act
        var run = Run(DocumentWithPet(
            """
            {
              "Pet": { "anyOf": [{ "$ref": "#/components/schemas/PetBase" }, { "$ref": "#/components/schemas/Tag" }], "discriminator": { "propertyName": "$type", "mapping": { "tag": "#/components/schemas/Tag" } } },
              "PetBase": { "required": ["tag"], "properties": { "tag": { "type": "string" } } },
              "Tag": { "required": ["$type", "tag"], "properties": { "$type": { "type": "string" }, "tag": { "type": "integer" } } }
            }
            """));

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.CodeOf("Pet").ShouldContain("public string? Tag2 { get; init; }");
        run.CodeOf("Tag").ShouldContain("public new required long Tag2 { get; init; }");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void ALineBreakInATextStaysInTheComment(string lineBreak)
    {
        // Act
        var run = Run(DocumentWith($$"""{ "summary": "First.{{lineBreak}}public class FromTheText;", "responses": {} }"""));

        // Assert
        run.Compilation.GetTypeByMetadataName("Test.Client.FromTheText").ShouldBeNull();
        run.Code.ShouldContain("/// public class FromTheText;");
        run.ShouldCompile();
    }

    [Fact]
    public void AColonInTheFirstPartOfAPathIsNotTheSchemeOfAnAddress()
    {
        // Act
        var run = Run("""{ "openapi": "3.0.3", "paths": { "/things:search": { "get": { "responses": {} } } } }""");

        // Assert
        run.Code.ShouldContain("$\"./things:search\"");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData("event")]
    [InlineData("required")]
    public void AnErrorRecordCanHaveTheNameOfAKeyword(string keyword)
    {
        // Act
        var run = Run(DocumentWith(
            $$"""{ "responses": { "409": { "content": { "application/problem+json": { "schema": { "properties": { "errorData": { "discriminator": { "propertyName": "$type", "mapping": { "{{keyword}}": "Taken" } } } } } } } } } }""",
            """{ "Taken": { "type": "object" } }"""));

        // Assert
        run.Code.ShouldContain($"public sealed record @{keyword}(");
        run.ShouldCompile();
    }

    [Theory]
    [InlineData(LanguageVersion.CSharp14, "public abstract record PostError")]
    [InlineData(LanguageVersion.Preview, ErrorRecordInPreview)]
    public void TheCompilerChecksEveryErrorWhenItCan(LanguageVersion languageVersion, string errorRecord)
    {
        // Act
        var run = Run(DocumentWith(
            """{ "responses": { "409": { "content": { "application/problem+json": { "schema": { "properties": { "errorData": { "discriminator": { "propertyName": "$type", "mapping": { "Taken": "Taken" } } } } } } } } } }""",
            """{ "Taken": { "type": "object" } }"""), languageVersion: languageVersion);

        // Assert
        run.Code.ShouldContain(errorRecord);
        run.ShouldCompile();
    }

#if NET11_0_OR_GREATER
    private const string ErrorRecordInPreview = "public closed record PostError";
#else
    private const string ErrorRecordInPreview = "public abstract record PostError";
#endif

    [Fact]
    public void AProjectWithoutTheHttpClientFactoryGetsNoRegistration()
    {
        // Arrange
        var references = _references.RemoveAll(static reference => reference.Display!.Contains("Microsoft.Extensions.Http", StringComparison.Ordinal));

        // Act
        var run = Run(DocumentWith("""{ "responses": {} }"""), references: references);

        // Assert
        run.Code.ShouldNotContain("AddTestClients");
        run.ShouldCompile();
    }

    [Fact]
    public void ALoginInTheDocumentDoesNotChangeTheClient()
    {
        // Arrange
        const string refusal = """{ "description": "No", "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/ProblemDetails" } } } }""";
        var document = DocumentWith(
            """{ "operationId": "AddThing", "responses": { "200": { "content": { "application/json": { "schema": { "type": "string" } } } } } }""",
            """{ "ProblemDetails": { "type": "object", "properties": { "title": { "type": ["null", "string"] } } } }""");
        var withLogin = document
            .Replace("\"operationId\"", """ "security": [{ "bearer": [] }, { "oidc": ["things"] }], "operationId" """, StringComparison.Ordinal)
            .Replace("\"schemas\"", """ "securitySchemes": { "bearer": { "type": "http", "scheme": "bearer" }, "oidc": { "type": "openIdConnect", "openIdConnectUrl": "https://login.test" } }, "schemas" """, StringComparison.Ordinal)
            .Replace("\"responses\": {", $$""" "responses": { "401": {{refusal}}, "403": {{refusal}}, """, StringComparison.Ordinal);

        // Act
        var run = Run(withLogin);

        // Assert
        withLogin.ShouldContain("securitySchemes");
        withLogin.ShouldContain("\"403\"");
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldContain("AddThingAsync");
        run.Code.ShouldBe(Run(document).Code);
        run.ShouldCompile();
    }

    [Fact]
    public void AFileThatIsNotAnOpenApiClientIsLeftAlone()
    {
        // Act
        var run = Run("not JSON", name: null);

        // Assert
        run.Diagnostics.ShouldBeEmpty();
        run.Code.ShouldBeEmpty();
    }

    [Fact]
    public void AChangeInTheCodeOfTheProjectDoesNotWriteTheClientAgain()
    {
        // Arrange
        var compilation = CreateCompilation(_references);
        GeneratorDriver driver = CreateDriver(DocumentWith("""{ "responses": {} }"""), "Test", "Test.Client", LanguageVersion.Latest).RunGenerators(compilation, CancellationToken);

        // Act
        driver = driver.RunGenerators(compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("public class Other;", cancellationToken: CancellationToken)), CancellationToken);

        // Assert
        driver.GetRunResult().Results[0].TrackedOutputSteps.SelectMany(static step => step.Value).SelectMany(static step => step.Outputs)
            .ShouldAllBe(static output => output.Reason == IncrementalStepRunReason.Cached);
    }

    private static string DocumentWithPet(string schemas) =>
        DocumentWith("""{ "responses": { "200": { "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Pet" } } } } } }""", schemas);

    private static string DocumentWith(string operation, string schemas = "{}") => $$"""
        {
          "openapi": "3.1.1",
          "paths": { "/things": { "post": { "tags": ["Things"], {{operation.TrimStart().TrimStart('{')}} } },
          "components": { "schemas": {{schemas}} }
        }
        """;

    private static GeneratorRun Run(
        string document,
        string? name = "Test",
        string clientNamespace = "Test.Client",
        LanguageVersion languageVersion = LanguageVersion.Latest,
        ImmutableArray<MetadataReference>? references = null)
    {
        CreateDriver(document, name, clientNamespace, languageVersion)
            .RunGeneratorsAndUpdateCompilation(CreateCompilation(references ?? _references, languageVersion), out var compilation, out var diagnostics, CancellationToken);

        return new GeneratorRun(compilation, diagnostics);
    }

    private static CSharpCompilation CreateCompilation(ImmutableArray<MetadataReference> references, LanguageVersion languageVersion = LanguageVersion.Latest) =>
        CSharpCompilation.Create(
            "Client",
            [CSharpSyntaxTree.ParseText("", new CSharpParseOptions(languageVersion))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, specificDiagnosticOptions: _hiddenByTheSdk));

    private static CSharpGeneratorDriver CreateDriver(string document, string? name, string clientNamespace, LanguageVersion languageVersion) => CSharpGeneratorDriver.Create(
        [new OpenApiClientGenerator().AsSourceGenerator()],
        [new DocumentFile(document)],
        new CSharpParseOptions(languageVersion),
        new ProjectOptions(name, clientNamespace),
        new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

    private sealed record GeneratorRun(Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics)
    {
        public string Code { get; } = string.Concat(Compilation.SyntaxTrees.Skip(1).Select(static tree => tree.ToString()));

        public string CodeOf(string recordName) => Compilation.SyntaxTrees
            .SelectMany(static tree => tree.GetRoot().DescendantNodes())
            .OfType<RecordDeclarationSyntax>()
            .Single(record => record.Identifier.Text == recordName)
            .ToString();

        public void ShouldCompile() =>
            Compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning).ShouldBeEmpty();
    }

    private sealed class DocumentFile(string document) : AdditionalText
    {
        public override string Path => "Test.json";

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(document);
    }

    private sealed class ProjectOptions(string? name, string clientNamespace) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new FileOptions(null, "");

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new FileOptions(name, clientNamespace);
    }

    private sealed class FileOptions(string? name, string clientNamespace) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        {
            value = name is null ? null : key switch
            {
                "build_metadata.AdditionalFiles.OpenApiClientName" => name,
                "build_metadata.AdditionalFiles.OpenApiClientNamespace" => clientNamespace,
                _ => null,
            };

            return value is not null;
        }
    }
}
