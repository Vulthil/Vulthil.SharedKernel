namespace Vulthil.Results;

/// <summary>
/// Makes an error record that derives from <see cref="Error"/> part of the public contract of an HTTP API. The problem
/// response of <c>Vulthil.SharedKernel.Api</c> then also has the name and the own properties of the record, OpenAPI
/// documents them, and <c>Vulthil.SharedKernel.Http</c> turns the response back into the same record.
/// </summary>
/// <remarks>
/// <para>
/// Every public property of the record goes to the client, so do not add the attribute to a record that holds internal
/// data. Without the attribute, the client gets only the code, the description and the field of the error.
/// </para>
/// <para>
/// The attribute on a base record also counts for the records that derive from it. The name of the record is part of the
/// response, so an old client does not recognize a record that got a new name.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PublicErrorAttribute : Attribute;
