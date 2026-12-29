using Microsoft.CodeAnalysis.CSharp;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// Finds the clients and their methods in a document.
/// </summary>
internal sealed class ClientReader(OpenApiDocument document, string documentName, Identifiers typeNames, TypeCatalog types, Action<string, string> reportUnsupported)
{
    private const string ErrorData = "errorData";

    // An OpenAPI document can list these headers, and its rules say that a client must ignore them there.
    private static readonly string[] _ignoredHeaders = ["Accept", "Content-Type", "Authorization"];

    public IReadOnlyList<ClientModel> Read() =>
        [.. document.Endpoints()
            .GroupBy(endpoint => Identifiers.ToPascalCase(TagOf(endpoint)), StringComparer.Ordinal)
            .Select(ReadClient)
            .Where(static client => client.Methods.Count > 0)];

    private string TagOf(Endpoint endpoint) => endpoint.Operation["tags"] is { Items: { Count: > 0 } tags } ? tags[0].Value : documentName;

    private ClientModel ReadClient(IGrouping<string, Endpoint> endpoints)
    {
        var clientName = typeNames.Add(endpoints.Key + "Client");
        var methodNames = new Identifiers();
        var methods = new List<MethodModel>();
        foreach (var endpoint in endpoints)
        {
            try
            {
                methods.Add(ReadMethod(endpoint, methodNames));
            }
            catch (UnsupportedEndpointException exception)
            {
                reportUnsupported(endpoint.ToString(), $"{exception.Message}. To leave it out, add VSKHTTP002 to NoWarn. A partial class '{clientName}' can have your own method.");
            }
        }

        return new ClientModel(clientName, methods);
    }

    private MethodModel ReadMethod(Endpoint endpoint, Identifiers methodNames)
    {
        var name = NameOf(endpoint);
        var parameters = ReadParameters(endpoint, name);
        var value = ReadValue(endpoint, name);
        var errors = ReadErrors(endpoint);

        return new MethodModel(methodNames.Add(name), endpoint, parameters, value, errors)
        {
            ErrorTypeName = errors.Count > 0 ? ErrorTypeNameOf(name, errors) : null,
        };
    }

    /// <summary>
    /// The records of the errors are nested in the record with this name, so they cannot have the same name.
    /// </summary>
    private string ErrorTypeNameOf(string methodName, IReadOnlyList<ErrorCaseModel> errors)
    {
        string name;
        do
        {
            name = typeNames.Add(methodName + "Error");
        }
        while (errors.Any(error => error.Name == name));

        return name;
    }

    /// <summary>
    /// Without an operation id, the name comes from the verb and the part of the path that the name of the client does not
    /// have: <c>GET /api/orders/{id}/lines</c> in <c>OrdersClient</c> is <c>GetByIdLines</c>.
    /// </summary>
    private string NameOf(Endpoint endpoint)
    {
        if (endpoint.Operation["operationId"] is { Value.Length: > 0 } operationId)
        {
            var name = Identifiers.ToPascalCase(operationId.Value);

            return name.Length > 5 && name.EndsWith("Async", StringComparison.Ordinal) ? name.Substring(0, name.Length - 5) : name;
        }

        var tag = Identifiers.ToPascalCase(TagOf(endpoint));
        var steps = endpoint.Path.Split('/')
            .Where(static step => step.Length > 0 && !step.Equals("api", StringComparison.OrdinalIgnoreCase))
            .Select(static step => step[0] == '{' ? "By" + Identifiers.ToPascalCase(step) : Identifiers.ToPascalCase(step))
            .Where(step => !step.Equals(tag, StringComparison.OrdinalIgnoreCase));

        return Identifiers.ToPascalCase(endpoint.Verb) + string.Concat(steps);
    }

    private IReadOnlyList<ParameterModel> ReadParameters(Endpoint endpoint, string methodName)
    {
        // These are the other names in a method.
        var identifiers = new Identifiers("httpClient", "query", "message", "cancellationToken");
        var parameters = (endpoint.PathItem["parameters"]?.Items ?? [])
            .Concat(endpoint.Operation["parameters"]?.Items ?? [])
            .Select(parameter => document.Follow(parameter) ?? throw new UnsupportedEndpointException($"the document has no '{parameter["$ref"]?.Value}'"))
            .GroupBy(static parameter => (Location: parameter["in"]?.Value, Name: parameter["name"]?.Value))
            .Select(static sameParameter => sameParameter.Last())
            .Where(static parameter => parameter["in"]?.Value != "header" || !_ignoredHeaders.Contains(parameter["name"]?.Value, StringComparer.OrdinalIgnoreCase))
            .Select(parameter => ReadParameter(parameter, methodName, identifiers))
            .ToList();

        var unknownPart = endpoint.PathParts()
            .Where(static part => part.IsParameter)
            .Select(static part => part.Text)
            .FirstOrDefault(name => !parameters.Exists(parameter => parameter.Location == ParameterLocation.Path && parameter.Name == name));
        if (unknownPart is not null)
        {
            throw new UnsupportedEndpointException($"the document does not describe the '{unknownPart}' in the path");
        }

        if (document.Follow(endpoint.Operation["requestBody"]) is { } body)
        {
            var schema = FindJson(body["content"]) ?? throw new UnsupportedEndpointException("the request has a body that is not JSON");
            var type = types.Find(schema, methodName + "Request");
            parameters.Add(new ParameterModel("body", identifiers.Add("request"), ParameterLocation.Body, type, body["required"]?.IsTrue == true));
        }

        return [.. parameters.OrderByDescending(static parameter => parameter.IsRequired)];
    }

    private ParameterModel ReadParameter(JsonNode parameter, string methodName, Identifiers identifiers)
    {
        var name = parameter["name"]?.Value ?? "";
        var location = parameter["in"]?.Value switch
        {
            "path" => ParameterLocation.Path,
            "query" => ParameterLocation.Query,
            "header" => ParameterLocation.Header,
            var other => throw new UnsupportedEndpointException($"the parameter '{name}' is in the {other}"),
        };
        var schema = parameter["schema"] ?? throw new UnsupportedEndpointException($"the parameter '{name}' has no schema");
        var type = types.Find(schema, methodName + Identifiers.ToPascalCase(name));

        // A list repeats the name for each item. The other styles write all items in one value.
        var isPlainList = type.Shape == CSharpTypeShape.ScalarList
            && location == ParameterLocation.Query
            && parameter["style"]?.Value is null or "form"
            && parameter["explode"]?.Value is null or "true";
        if (type.Shape != CSharpTypeShape.Scalar && !isPlainList)
        {
            throw new UnsupportedEndpointException($"the parameter '{name}' is not a simple value");
        }

        return new ParameterModel(name, identifiers.Add(Identifiers.ToCamelCase(name)), location, type, location == ParameterLocation.Path || parameter["required"]?.IsTrue == true);
    }

    private CSharpType? ReadValue(Endpoint endpoint, string methodName)
    {
        var contents = Responses(endpoint)
            .Where(static response => response.Status[0] == '2')
            .Select(static response => response.Response["content"] is { Names.Count: > 0 } content ? content : null)
            .ToList();
        if (contents.TrueForAll(static content => content is null))
        {
            return null;
        }

        // A value of a result is never null, so the JSON null is an answer without a body.
        var values = contents
            .Select(content => content is null ? null : types.Find(FindJson(content) ?? throw new UnsupportedEndpointException("the answer is not JSON"), methodName + "Response") with { IsNullable = false })
            .Distinct()
            .ToArray();

        return values is [{ } value] ? value : throw new UnsupportedEndpointException("its successful answers have different bodies");
    }

    /// <summary>
    /// Finds the errors that <c>Vulthil.SharedKernel.Api</c> documents for the error records with a <c>PublicErrorAttribute</c>.
    /// </summary>
    private List<ErrorCaseModel> ReadErrors(Endpoint endpoint)
    {
        var errors = new List<ErrorCaseModel>();
        foreach (var discriminator in Responses(endpoint)
            .Where(static response => response.Status[0] != '2')
            .Select(response => FindJson(response.Response["content"]))
            .Select(FindErrorData)
            .Select(static errorData => errorData?["discriminator"])
            .Where(static discriminator => discriminator?["propertyName"] is not null))
        {
            var mapping = discriminator!["mapping"];
            foreach (var name in (mapping?.Names ?? []).Where(name => SyntaxFacts.IsValidIdentifier(name) && !errors.Exists(error => error.Name == name)))
            {
                if (document.Follow(document.Find(mapping![name]!.Value)) is { } schema)
                {
                    types.IgnoreDiscriminator(schema, discriminator);
                    errors.Add(new ErrorCaseModel(name, types.PropertiesOf(schema, name)));
                }
            }
        }

        return errors;
    }

    private JsonNode? FindErrorData(JsonNode? problemSchema) => problemSchema is null
        ? null
        : types.Parts(problemSchema).Select(static part => part["properties"]?[ErrorData]).Select(document.Follow).FirstOrDefault(static errorData => errorData is not null);

    private IEnumerable<(string Status, JsonNode Response)> Responses(Endpoint endpoint)
    {
        var responses = endpoint.Operation["responses"];
        foreach (var status in responses?.Names ?? [])
        {
            if (status.Length > 0 && document.Follow(responses![status]) is { } response)
            {
                yield return (status, response);
            }
        }
    }

    private static JsonNode? FindJson(JsonNode? content)
    {
        var name = content?.Names.FirstOrDefault(static mediaType =>
            mediaType.Split(';')[0].Trim() is var type
            && (type.EndsWith("/json", StringComparison.OrdinalIgnoreCase) || type.EndsWith("+json", StringComparison.OrdinalIgnoreCase)));

        return name is null ? null : content![name]!["schema"];
    }
}
