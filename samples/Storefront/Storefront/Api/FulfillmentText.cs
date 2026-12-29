using Orders.Client;

namespace Storefront.Api;

/// <summary>
/// The text that the pages show for the fulfillment of an order. The generated client has one type for each status.
/// </summary>
public static class FulfillmentText
{
    public static string Of(OrderDto order) => order.Fulfillments.Count == 0 ? "Not started" : Of(order.Fulfillments[0].Status);

    private static string Of(FulfillmentStatus status) => status switch
    {
        FulfillmentStatusInProgressStatus => "In progress",
        FulfillmentStatusCompletedStatus completed => $"Completed after {completed.ScanCount} scans",
        FulfillmentStatusFailedStatus failed => $"Failed: {failed.ErrorMessage}",
        _ => "Unknown",
    };
}
