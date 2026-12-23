using Shipments.Domain;
using Vulthil.Results;
using Vulthil.SharedKernel.Application.Messaging;

namespace Shipments.Application.Shipments;

/// <summary>
/// The outcome lists what can go wrong in its type. A command with no value to return uses <see cref="Success"/> as
/// the value type.
/// </summary>
public sealed record RescheduleDeliveryCommand(Guid ShipmentId, DateTimeOffset EstimatedDeliveryUtc)
    : ICommand<Outcome<Success, RescheduleDeliveryError>>;
