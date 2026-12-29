using Microsoft.Extensions.DependencyInjection;

namespace Orders.Client;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the generated clients of the Orders API as typed clients.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="baseAddress">The address of the Orders service.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOrdersClients(this IServiceCollection services, Uri baseAddress)
    {
        services.AddHttpClient<OrdersClient>(client => client.BaseAddress = baseAddress);
        services.AddHttpClient<FulfillmentsClient>(client => client.BaseAddress = baseAddress);

        return services;
    }
}
