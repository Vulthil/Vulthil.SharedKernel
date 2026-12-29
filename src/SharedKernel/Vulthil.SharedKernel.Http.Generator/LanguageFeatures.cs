using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Vulthil.SharedKernel.Http.Generator;

/// <summary>
/// What the project of the client can use.
/// </summary>
/// <param name="HasClosedTypes">The compiler can check that a <c>switch</c> handles every record of a base record.</param>
/// <param name="HasHttpClientFactory">The project references Microsoft.Extensions.Http.</param>
internal sealed record LanguageFeatures(bool HasClosedTypes, bool HasHttpClientFactory)
{
    // The generator compiles against an older compiler, which has no name for C# 15.
    private const LanguageVersion CSharp15 = (LanguageVersion)1500;

    public string BaseRecordModifier => HasClosedTypes ? "closed" : "abstract";

    public static LanguageFeatures Of(Compilation compilation) => new(
        compilation is CSharpCompilation { LanguageVersion: >= CSharp15 }
            && compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.IsClosedTypeAttribute") is not null,
        compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions") is not null);
}
