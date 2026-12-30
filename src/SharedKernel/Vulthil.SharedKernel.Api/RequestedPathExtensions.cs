using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Vulthil.SharedKernel.Api;

internal static class RequestedPathExtensions
{
    /// <summary>
    /// Returns the path that the client asked for. ASP.NET Core changes <see cref="HttpRequest.Path"/> to the path of an
    /// error page or a status code page of the application before that page, or an exception handler, runs.
    /// </summary>
    public static PathString GetRequestedPath(this HttpContext httpContext)
    {
        // The status code page comes first: when that page throws, the exception feature has the path of the page.
        if (httpContext.Features.Get<IStatusCodeReExecuteFeature>() is { } statusCodePage)
        {
            return new PathString(statusCodePage.OriginalPath);
        }

        return httpContext.Features.Get<IExceptionHandlerPathFeature>() is { } failure
            ? new PathString(failure.Path)
            : httpContext.Request.Path;
    }
}
