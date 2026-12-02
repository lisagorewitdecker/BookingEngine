using BookingEngine.Api.Common.Authentication;
using Microsoft.Extensions.Options;

namespace BookingEngine.Api.Features.Admin;

public sealed class RequireAdminKeyEndpointFilter(IOptions<AdminApiOptions> options) : IEndpointFilter
{
    private const string HeaderName = "X-Admin-Key";

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var configuredKey = options.Value.ApiKey;
        var suppliedKey = context.HttpContext.Request.Headers[HeaderName].ToString();
        if (!SharedSecret.Matches(configuredKey, suppliedKey))
        {
            return ValueTask.FromResult<object?>(Results.Unauthorized());
        }

        return next(context);
    }
}