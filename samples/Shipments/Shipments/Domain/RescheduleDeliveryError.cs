using Vulthil.Results;

namespace Shipments.Domain;

/// <summary>
/// The errors of a reschedule. The record is closed, so the compiler knows every error and warns about a
/// <c>switch</c> that misses one, and OpenAPI documents the status code of each.
/// </summary>
public closed record RescheduleDeliveryError(string Code, string Description) : Error(Code, Description);

[ErrorType(ErrorType.NotFound)]
public sealed record ShipmentNotFound(Guid ShipmentId)
    : RescheduleDeliveryError("Shipment.NotFound", $"Shipment {ShipmentId} was not found.");

[ErrorType(ErrorType.Conflict)]
public sealed record AlreadyDelivered(DateTimeOffset DeliveredAtUtc)
    : RescheduleDeliveryError("Shipment.AlreadyDelivered", "A delivered shipment cannot be rescheduled.");
