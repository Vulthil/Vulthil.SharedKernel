namespace Vulthil.SharedKernel.Api;

/// <summary>
/// Options for the traffic drain that <see cref="DependencyInjection.AddTrafficDrain(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>
/// registers, bound from the <see cref="SectionName"/> configuration section.
/// </summary>
public sealed class TrafficDrainOptions
{
    /// <summary>
    /// The configuration section the options bind from.
    /// </summary>
    public const string SectionName = "TrafficDrain";

    /// <summary>
    /// Gets or sets how long the application keeps serving after it reports not ready, before its services stop. The
    /// load balancer or orchestrator in front of the application needs this time to stop sending it traffic.
    /// </summary>
    /// <value>
    /// The drain duration. When it is not set: 10 seconds when the application runs in Kubernetes (the
    /// <c>KUBERNETES_SERVICE_HOST</c> configuration value is set), otherwise zero. Zero or less means no wait.
    /// </value>
    /// <remarks>
    /// The wait is part of <c>HostOptions.ShutdownTimeout</c>, so it shortens the time the services get to stop.
    /// Behind a load balancer that polls the readiness endpoint, set at least the poll interval times the number of
    /// failed polls after which it removes the application.
    /// </remarks>
    public TimeSpan? Duration { get; set; }
}
