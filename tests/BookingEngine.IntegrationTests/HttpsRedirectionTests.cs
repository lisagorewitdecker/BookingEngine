using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace BookingEngine.IntegrationTests;

public sealed class HttpsRedirectionTests
{
    [Fact]
    public async Task HealthRequest_WithoutHttpsPort_DoesNotLogRedirectionWarning()
    {
        var logs = new LogCapture();
        await using var factory = CreateFactory().WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(logs.Entries, entry =>
            entry.Category == "Microsoft.AspNetCore.HttpsPolicy.HttpsRedirectionMiddleware" &&
            entry.Message.Contains("Failed to determine the https port for redirect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HealthRequest_WithHttpsPort_RedirectsToConfiguredPort()
    {
        await using var factory = CreateFactory(settings => settings["https_port"] = "8443");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("https://localhost:8443/health", response.Headers.Location?.OriginalString);
    }

    private static WebApplicationFactory<Program> CreateFactory(Action<Dictionary<string, string?>>? configure = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Database:ApplyMigrationsOnStartup"] = "false",
            ["ConnectionStrings:bookingdb"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
            ["Auth:AllowUnsignedDevTokens"] = "false",
            ["Jwt:SigningKey"] = "https-redirection-tests-signing-key-32-bytes!!",
            ["Jwt:Issuer"] = "booking-engine-https-redirection-tests",
            ["Jwt:Audience"] = "booking-engine-https-redirection-test-client"
        };
        configure?.Invoke(settings);

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(string categoryName, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue(new LogEntry(categoryName, formatter(state, exception)));
            }
        }

        public sealed record LogEntry(string Category, string Message);
    }
}