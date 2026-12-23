using Orders.ExternalServices;
using Vulthil.Results;
using Vulthil.SharedKernel.Api;

namespace Orders.Endpoints;

public static class GetShippingQuote
{
    [ErrorType(ErrorType.NotFound)]
    public sealed record QuoteNotFound(string Country) : Error("ShippingQuote.NotFound", $"No quote for {Country}.");

    public union ShippingQuoteError(QuoteNotFound, ServiceUnavailable);

    /// <summary>
    /// Calls the external rates API through the typed client and turns a transport failure into a failed outcome, so
    /// the caller gets a problem response instead of an unhandled exception.
    /// </summary>
    public sealed class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app) =>
            app.MapGet("shipping-quotes/{country}", async (string country, IShippingRatesClient ratesClient, CancellationToken cancellationToken) =>
                {
                    var outcome = await GetQuoteAsync(ratesClient, country, cancellationToken);
                    return outcome.ToIResult();
                })
                .WithName("GetShippingQuote");

        private static async Task<Outcome<ShippingQuote, ShippingQuoteError>> GetQuoteAsync(IShippingRatesClient ratesClient, string country, CancellationToken cancellationToken)
        {
            try
            {
                var quote = await ratesClient.GetQuoteAsync(country, cancellationToken);
                if (quote is null)
                {
                    return (ShippingQuoteError)new QuoteNotFound(country);
                }

                return quote;
            }
            catch (HttpRequestException)
            {
                return (ShippingQuoteError)new ServiceUnavailable("shipping-rates");
            }
        }
    }
}
