using Microsoft.Extensions.DependencyInjection;

namespace Shipments.Client;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the generated client of the Shipments API as a typed client.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="baseAddress">The address of the Shipments service.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddShipmentsClient(this IServiceCollection services, Uri baseAddress)
    {
        services.AddHttpClient<ShipmentsClient>(client => client.BaseAddress = baseAddress);

        return services;
    }
}
