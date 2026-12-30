using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vulthil.Extensions.Hosting;

namespace Vulthil.xUnit;

internal static class HostedServicePauses
{
    public static void Apply(IServiceCollection services, IReadOnlyCollection<Func<Type, bool>> predicates)
    {
        var hostedServices = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService) && !descriptor.IsKeyedService)
            .ToList();
        if (predicates.Any(predicate => !hostedServices.Exists(descriptor => predicate(ImplementationTypeOf(descriptor)))))
        {
            throw new InvalidOperationException(
                "A PauseDuringReset call of the factory matches no hosted service of the test host. " +
                $"The test host has these hosted services: {string.Join(", ", hostedServices.Select(descriptor => $"'{ImplementationTypeOf(descriptor)}'"))}.");
        }

        var servicesToPause = hostedServices.Where(descriptor =>
            !ImplementationTypeOf(descriptor).IsAssignableTo(typeof(IRestartableHostedService))
            && predicates.Any(predicate => predicate(ImplementationTypeOf(descriptor))));
        foreach (var descriptor in servicesToPause)
        {
            // Replaced in place, because the host starts its hosted services in the order of their registrations.
            services[services.IndexOf(descriptor)] = MakePausable(descriptor);
        }
    }

    private static ServiceDescriptor MakePausable(ServiceDescriptor descriptor)
    {
        var implementationType = ImplementationTypeOf(descriptor);
        if (implementationType.IsAssignableTo(typeof(IHostedLifecycleService)))
        {
            throw new InvalidOperationException(
                $"The hosted service '{implementationType}' cannot be paused, because it is an {nameof(IHostedLifecycleService)}: " +
                "a pause calls only StopAsync and StartAsync, not the other steps of its lifecycle.");
        }

        return ServiceDescriptor.Singleton<IHostedService>(provider => new PausableHostedService(
            implementationType.Name,
            () => CreateService(descriptor, provider),
            disposeService: descriptor.ImplementationInstance is null,
            provider.GetRequiredService<IHostApplicationLifetime>(),
            provider.GetRequiredService<IOptions<HostOptions>>(),
            provider.GetRequiredService<ILogger<PausableHostedService>>()));
    }

    internal static IHostedService CreateService(ServiceDescriptor descriptor, IServiceProvider provider) =>
        (IHostedService)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));

    // A factory is a Func<IServiceProvider, TImplementation>, so its type tells what it creates without a call to it.
    private static Type ImplementationTypeOf(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType
        ?? descriptor.ImplementationInstance?.GetType()
        ?? descriptor.ImplementationFactory!.GetType().GenericTypeArguments[1];
}
