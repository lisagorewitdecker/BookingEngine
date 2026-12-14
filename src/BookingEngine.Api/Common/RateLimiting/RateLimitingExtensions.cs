using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace BookingEngine.Api.Common.RateLimiting;

public static class RateLimitingExtensions
{
    public const string SlotLookupPolicy = "public-slot-lookup";
    public const string BookingCreatePolicy = "public-booking-create";

    public static IServiceCollection AddBookingEngineRateLimiting(this IServiceCollection services)
    {
        services.AddOptions<PublicRateLimitOptions>()
            .BindConfiguration(PublicRateLimitOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(SlotLookupPolicy, context =>
            {
                var rateLimitOptions = context.RequestServices
                    .GetRequiredService<IOptions<PublicRateLimitOptions>>()
                    .Value;

                return CreatePartition(
                    context,
                    rateLimitOptions.SlotLookupPermitLimit,
                    rateLimitOptions.WindowSeconds,
                    rateLimitOptions.Enabled);
            });
            options.AddPolicy(BookingCreatePolicy, context =>
            {
                var rateLimitOptions = context.RequestServices
                    .GetRequiredService<IOptions<PublicRateLimitOptions>>()
                    .Value;

                return CreatePartition(
                    context,
                    rateLimitOptions.BookingCreatePermitLimit,
                    rateLimitOptions.WindowSeconds,
                    rateLimitOptions.Enabled);
            });
            options.OnRejected = async (rejection, _) =>
            {
                var httpContext = rejection.HttpContext;
                var rateLimitOptions = httpContext.RequestServices
                    .GetRequiredService<IOptions<PublicRateLimitOptions>>()
                    .Value;
                var retryAfter = rejection.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterValue)
                    ? retryAfterValue
                    : TimeSpan.FromSeconds(rateLimitOptions.WindowSeconds);
                var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));

                httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                httpContext.Response.Headers["Retry-After"] = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

                var problemDetails = new ProblemDetails
                {
                    Title = "Too Many Requests",
                    Status = StatusCodes.Status429TooManyRequests,
                    Detail = $"Too many requests from this address. Try again in {retryAfterSeconds} seconds.",
                    Type = "https://httpstatuses.io/429",
                    Instance = $"{httpContext.Request.Method} {httpContext.Request.Path}"
                };
                problemDetails.Extensions["traceId"] = httpContext.TraceIdentifier;

                var problemDetailsService = httpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
                await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
                {
                    HttpContext = httpContext,
                    ProblemDetails = problemDetails
                });
            };
        });

        return services;
    }

    public static string GetClientAddressKey(IPAddress? remoteAddress)
    {
        if (remoteAddress is null)
        {
            return "unknown";
        }

        if (remoteAddress.IsIPv4MappedToIPv6)
        {
            remoteAddress = remoteAddress.MapToIPv4();
        }

        if (remoteAddress.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return remoteAddress.ToString();
        }

        var addressBytes = remoteAddress.GetAddressBytes();
        Array.Clear(addressBytes, 8, 8);
        return $"{new IPAddress(addressBytes)}/64";
    }

    private static RateLimitPartition<string> CreatePartition(
        HttpContext context,
        int permitLimit,
        int windowSeconds,
        bool enabled)
    {
        var partitionKey = GetClientAddressKey(context.Connection.RemoteIpAddress);
        if (!enabled)
        {
            return RateLimitPartition.GetNoLimiter(partitionKey);
        }

        var windowTicks = TimeSpan.FromSeconds(windowSeconds).Ticks;
        var replenishmentPeriod = TimeSpan.FromTicks(Math.Max(1, windowTicks / permitLimit));

        return RateLimitPartition.GetTokenBucketLimiter(partitionKey, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = permitLimit,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = replenishmentPeriod,
            AutoReplenishment = true,
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }
}