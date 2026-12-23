using Vulthil.Results;

namespace Orders.ExternalServices;

[ErrorType(ErrorType.Failure)]
public sealed record ServiceUnavailable(string Service)
    : Error("ExternalService.Unavailable", $"The {Service} service did not answer.");
