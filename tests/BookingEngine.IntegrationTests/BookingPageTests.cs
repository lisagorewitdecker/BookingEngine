using System.Net;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BookingEngine.IntegrationTests;

[Collection("Outbox worker recovery")]
public sealed class BookingPageTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task BookingPageAndAssets_AreServedForUnknownTenantQuery()
    {
        using var client = factory.CreateClient();

        using var page = await client.GetAsync($"/booking/?tenantId={Guid.NewGuid()}&resourceId={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("href=\"data:,\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"dashboard-link\"", html, StringComparison.Ordinal);
        Assert.Contains("Select a time slot", html, StringComparison.Ordinal);
        Assert.Contains("booking.js", html, StringComparison.Ordinal);

        using var stylesheet = await client.GetAsync("/booking/booking.css");
        Assert.Equal(HttpStatusCode.OK, stylesheet.StatusCode);
        Assert.Equal("text/css", stylesheet.Content.Headers.ContentType?.MediaType);

        using var script = await client.GetAsync("/booking/booking.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.StartsWith("text/", script.Content.Headers.ContentType!.MediaType, StringComparison.Ordinal);
        var scriptContent = await script.Content.ReadAsStringAsync();
        Assert.Contains("BookingCancelledEvent", scriptContent, StringComparison.Ordinal);
        Assert.Contains("A time slot became available.", scriptContent, StringComparison.Ordinal);
        Assert.Contains("Return to the dashboard and open a resource booking link.", scriptContent, StringComparison.Ordinal);
        Assert.Contains("if (response.status < 500) lastRequest = null;", scriptContent, StringComparison.Ordinal);

        using var signalRClient = await client.GetAsync("/lib/signalr/signalr.min.js");
        Assert.Equal(HttpStatusCode.OK, signalRClient.StatusCode);
        Assert.StartsWith("text/", signalRClient.Content.Headers.ContentType!.MediaType, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BookingPage_WithoutTrailingSlash_RedirectsToDirectoryUrl()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/booking");

        Assert.InRange((int)response.StatusCode, 300, 399);
        Assert.EndsWith("/booking/", response.Headers.Location?.PathAndQuery, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/bookings", "/booking/")]
    [InlineData("/bookings/", "/booking/")]
    [InlineData("/Bookings", "/booking/")]
    [InlineData(
        "/bookings?tenantId=7b6f6c0e-6a0f-4f5e-9d53-0c5b2f6f3a11&resourceName=Test%20Room",
        "/booking/?tenantId=7b6f6c0e-6a0f-4f5e-9d53-0c5b2f6f3a11&resourceName=Test%20Room")]
    public async Task BookingsPath_RedirectsToBookingPage(string requestPath, string expectedLocation)
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync(requestPath);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task BookingsPath_FollowedRedirect_ServesBookingPage()
    {
        using var client = factory.CreateClient();

        using var page = await client.GetAsync("/bookings");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("/booking/", page.RequestMessage?.RequestUri?.AbsolutePath);
        Assert.Contains("Select a time slot", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}