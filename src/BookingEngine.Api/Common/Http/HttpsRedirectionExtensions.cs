using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.Extensions.Options;

namespace BookingEngine.Api.Common.Http;

public static class HttpsRedirectionExtensions
{
    public static WebApplication UseHttpsRedirectionWhenAvailable(this WebApplication app)
    {
        var hasHttpsPort = new Lazy<bool>(() =>
        {
            var options = app.Services.GetRequiredService<IOptions<HttpsRedirectionOptions>>().Value;
            if (options.HttpsPort is > 0)
            {
                return true;
            }

            if (HasValidPort(app.Configuration["https_port"]) ||
                HasValidPort(app.Configuration["ASPNETCORE_HTTPS_PORT"]))
            {
                return true;
            }

            var server = app.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            return addresses?.Any(address =>
                Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) == true;
        });

        app.UseWhen(_ => hasHttpsPort.Value, branch => branch.UseHttpsRedirection());
        return app;
    }

    private static bool HasValidPort(string? value) =>
        int.TryParse(value, out var port) && port > 0;
}