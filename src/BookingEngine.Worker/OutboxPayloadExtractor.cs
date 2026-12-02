using System.Text.Json;

namespace BookingEngine.Worker;

/// <summary>
/// Extracts tenant ID from outbox payload JSON, handling camelCase, PascalCase, snake_case,
/// nested wrapper objects (booking, data, payload), and missing/null values safely.
/// </summary>
public static class OutboxPayloadExtractor
{
    private static readonly string[] DirectTenantKeys =
    [
        "tenantId",
        "TenantId",
        "tenant_id"
    ];

    private static readonly string[] NestedContainerKeys =
    [
        "booking",
        "data",
        "payload"
    ];

    /// <summary>
    /// Attempts to extract tenant ID from a parsed JSON payload element.
    /// </summary>
    /// <param name="payloadElement">The root JSON element to extract from.</param>
    /// <returns>The tenant ID as a string, or null if not found, missing, or invalid.</returns>
    public static string? TryExtractTenantId(JsonElement payloadElement)
    {
        if (payloadElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // 1. Check top-level keys (camelCase first)
        var direct = TryReadTenantProperty(payloadElement);
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        // 2. Check common nested wrapper objects (e.g., payload.booking.tenantId)
        foreach (var containerKey in NestedContainerKeys)
        {
            if (TryGetPropertyCaseInsensitive(payloadElement, containerKey, out var container) &&
                container.ValueKind == JsonValueKind.Object)
            {
                var nested = TryReadTenantProperty(container);
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static string? TryReadTenantProperty(JsonElement obj)
    {
        foreach (var key in DirectTenantKeys)
        {
            if (!TryGetPropertyCaseInsensitive(obj, key, out var prop))
            {
                continue;
            }

            switch (prop.ValueKind)
            {
                case JsonValueKind.String:
                    var str = prop.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(str))
                    {
                        return str;
                    }
                    break;

                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return prop.ToString();
            }
        }

        return null;
    }

    private static bool TryGetPropertyCaseInsensitive(
        JsonElement obj,
        string propertyName,
        out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
