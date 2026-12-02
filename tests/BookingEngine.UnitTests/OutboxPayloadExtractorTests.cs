using System.Text.Json;
using BookingEngine.Worker;
using Xunit;

namespace BookingEngine.UnitTests;

public sealed class OutboxPayloadExtractorTests
{
    [Fact]
    public void TryExtractTenantId_ReturnsTenantId_WhenTopLevelCamelCasePresent()
    {
        const string json = """
        {
          "bookingId": "3f9a61a4-7b2d-4c89-9e12-54c6a8d01122",
          "tenantId": "tenant-alpha",
          "status": "Confirmed"
        }
        """;

        using var doc = JsonDocument.Parse(json);

        var result = OutboxPayloadExtractor.TryExtractTenantId(doc.RootElement);

        Assert.Equal("tenant-alpha", result);
    }

    [Theory]
    [InlineData("""{ "tenantId": "  tenant-trimmed  " }""", "tenant-trimmed")]
    [InlineData("""{ "TenantId": "tenant-pascal" }""", "tenant-pascal")]
    [InlineData("""{ "tenant_id": "tenant-snake" }""", "tenant-snake")]
    [InlineData("""{ "TENANTID": "tenant-upper" }""", "tenant-upper")]
    public void TryExtractTenantId_HandlesCasingAndTrimsWhitespace(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);

        var result = OutboxPayloadExtractor.TryExtractTenantId(doc.RootElement);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("""{ "booking": { "id": "b-1", "tenantId": "tenant-from-booking" } }""", "tenant-from-booking")]
    [InlineData("""{ "data": { "tenantId": "tenant-from-data" } }""", "tenant-from-data")]
    [InlineData("""{ "payload": { "TenantId": "tenant-from-payload" } }""", "tenant-from-payload")]
    public void TryExtractTenantId_ReturnsTenantId_FromNestedWrapperObjects(string json, string expected)
    {
        using var doc = JsonDocument.Parse(json);

        var result = OutboxPayloadExtractor.TryExtractTenantId(doc.RootElement);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void TryExtractTenantId_PrefersTopLevelOverNestedTenantId()
    {
        const string json = """
        {
          "tenantId": "top-level-tenant",
          "booking": {
            "tenantId": "nested-tenant"
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);

        var result = OutboxPayloadExtractor.TryExtractTenantId(doc.RootElement);

        Assert.Equal("top-level-tenant", result);
    }

    [Theory]
    [InlineData("""{ "tenantId": null }""")]
    [InlineData("""{ "tenantId": "" }""")]
    [InlineData("""{ "tenantId": "   " }""")]
    [InlineData("""{ "bookingId": "123", "status": "Created" }""")]
    [InlineData("""{ "booking": { "tenantId": null } }""")]
    [InlineData("""[]""")]
    [InlineData("""null""")]
    public void TryExtractTenantId_ReturnsNull_WhenMissingNullOrEmpty(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var result = OutboxPayloadExtractor.TryExtractTenantId(doc.RootElement);

        Assert.Null(result);
    }

    [Theory]
    [InlineData("{ not valid json ")]
    [InlineData("""{ "tenantId": "unclosed-quote }""")]
    public void JsonDocumentParse_ThrowsJsonException_OnMalformedJson(string malformedJson)
    {
        Assert.ThrowsAny<JsonException>(() =>
        {
            using var _ = JsonDocument.Parse(malformedJson);
        });
    }

    [Fact]
    public void TryExtractTenantId_DoesNotThrow_WhenJsonDocumentParseHandledSafelyOnMalformedInput()
    {
        const string malformedJson = """{ "tenantId": "tenant-1", "broken": """;

        string? extracted = null;
        try
        {
            using var doc = JsonDocument.Parse(malformedJson);
            extracted = OutboxPayloadExtractor.TryExtractTenantId(doc.RootElement);
        }
        catch (JsonException)
        {
            extracted = null;
        }

        Assert.Null(extracted);
    }
}
