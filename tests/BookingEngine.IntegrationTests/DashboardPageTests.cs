using System.Net;
using BookingEngine.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BookingEngine.IntegrationTests;

[Collection(BookingEngineTestCollection.Name)]
public sealed class DashboardPageTests(BookingEngineWebAppFactory factory)
{
    [Fact]
    public async Task DashboardAndAssets_AreServedWithoutAuthentication()
    {
        using var client = factory.CreateClient();

        using var page = await client.GetAsync("/dashboard/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("href=\"data:,\"", html, StringComparison.Ordinal);
        Assert.Contains("bootstrap.min.css", html, StringComparison.Ordinal);
        Assert.Contains("signalr.min.js", html, StringComparison.Ordinal);
        Assert.Contains("dashboard.js", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"tenant-id\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"access-token\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"load-more-bookings\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"cancel-error\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"resource-active\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"token-expiry\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"token-warning\"", html, StringComparison.Ordinal);
        Assert.Contains("Use a new token", html, StringComparison.Ordinal);

        using var stylesheet = await client.GetAsync("/dashboard/dashboard.css");
        Assert.Equal(HttpStatusCode.OK, stylesheet.StatusCode);
        Assert.Equal("text/css", stylesheet.Content.Headers.ContentType?.MediaType);

        using var script = await client.GetAsync("/dashboard/dashboard.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        var scriptContent = await script.Content.ReadAsStringAsync();
        Assert.Contains("load-more-bookings", scriptContent, StringComparison.Ordinal);
        Assert.Contains("result.nextCursor", scriptContent, StringComparison.Ordinal);
        Assert.Contains("readTokenTenantIds", scriptContent, StringComparison.Ordinal);
        Assert.Contains("rememberTenantInAddress(state.tenantId)", scriptContent, StringComparison.Ordinal);
        Assert.Contains("byId(\"cancel-error\").textContent = error.message", scriptContent, StringComparison.Ordinal);
        Assert.Contains("editResource.textContent = \"Edit\"", scriptContent, StringComparison.Ordinal);
        Assert.Contains("readTokenExpiry", scriptContent, StringComparison.Ordinal);
        Assert.Contains("readSession", scriptContent, StringComparison.Ordinal);
        Assert.Contains("if (response.status === 401)", scriptContent, StringComparison.Ordinal);
        Assert.Contains("if (response.status === 403)", scriptContent, StringComparison.Ordinal);
        Assert.Contains("Open booking page", scriptContent, StringComparison.Ordinal);

        using var bootstrap = await client.GetAsync("/lib/bootstrap/bootstrap.min.css");
        Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);

        using var bootstrapBundle = await client.GetAsync("/lib/bootstrap/bootstrap.bundle.min.js");
        Assert.Equal(HttpStatusCode.OK, bootstrapBundle.StatusCode);

        using var signalR = await client.GetAsync("/lib/signalr/signalr.min.js");
        Assert.Equal(HttpStatusCode.OK, signalR.StatusCode);
    }

    [Fact]
    public async Task Dashboard_WithoutTrailingSlash_RedirectsToDirectoryUrl()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/dashboard");

        Assert.InRange((int)response.StatusCode, 300, 399);
        Assert.EndsWith("/dashboard/", response.Headers.Location?.PathAndQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Root_RedirectsToDashboard()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/dashboard/", response.Headers.Location?.OriginalString);
    }
}