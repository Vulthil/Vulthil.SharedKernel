using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Vulthil.Results;

namespace Vulthil.SharedKernel.Api;

/// <summary>
/// The name and the own properties of a public error record, as the <c>errorData</c> member of a problem response. The
/// properties that every <see cref="Error"/> has are left out, because the problem already has the code, the description
/// and the field.
/// </summary>
/// <param name="error">An error record with a <see cref="PublicErrorAttribute"/>.</param>
[JsonConverter(typeof(ErrorDataJsonConverter))]
internal sealed class ErrorData(Error error)
{
    public Error Error { get; } = error;

    /// <summary>
    /// Returns the JSON names of the properties that the record inherits from <see cref="Error"/>.
    /// </summary>
    public static IEnumerable<string> InheritedPropertyNames(Type errorRecord, JsonSerializerOptions options) =>
        options.GetTypeInfo(errorRecord).Properties
            .Where(static property => property.AttributeProvider is MemberInfo member && member.DeclaringType == typeof(Error))
            .Select(static property => property.Name);

    private sealed class ErrorDataJsonConverter : JsonConverter<ErrorData>
    {
        public override ErrorData Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("The API only writes error data.");

        public override void Write(Utf8JsonWriter writer, ErrorData value, JsonSerializerOptions options)
        {
            var errorRecord = value.Error.GetType();
            var properties = JsonSerializer.SerializeToNode(value.Error, errorRecord, options)!.AsObject();
            foreach (var inherited in InheritedPropertyNames(errorRecord, options))
            {
                properties.Remove(inherited);
            }

            // A record that takes part in JSON polymorphism can write a discriminator of its own, which is not the name
            // that a client looks for.
            properties.Remove(ProblemMembers.ErrorDataType);
            properties.Insert(0, ProblemMembers.ErrorDataType, JsonValue.Create(errorRecord.Name));

            properties.WriteTo(writer, options);
        }
    }
}
