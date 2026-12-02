using System.Text.Json;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace BookingEngine.UnitTests;

public sealed class GlobalExceptionHandlerTests
{
    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status413PayloadTooLarge, StatusCodes.Status413PayloadTooLarge)]
    [InlineData(StatusCodes.Status415UnsupportedMediaType, StatusCodes.Status415UnsupportedMediaType)]
    [InlineData(499, 499)]
    [InlineData(StatusCodes.Status500InternalServerError, StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status503ServiceUnavailable, StatusCodes.Status400BadRequest)]
    [InlineData(399, StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status200OK, StatusCodes.Status400BadRequest)]
    [InlineData(0, StatusCodes.Status400BadRequest)]
    public async Task TryHandleAsync_BadHttpRequestException_Preserves4xxAndClampsOthersTo400(
        int inputStatusCode,
        int expectedStatusCode)
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, logger, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());
        var exception = new BadHttpRequestException("Invalid request.", inputStatusCode);

        var handled = await handler.TryHandleAsync(httpContext, exception, CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(expectedStatusCode, httpContext.Response.StatusCode);

        using var document = await ReadProblemDetailsAsync(httpContext);
        var root = document.RootElement;
        Assert.Equal(expectedStatusCode, root.GetProperty("status").GetInt32());
        Assert.Equal("request.bad_request", root.GetProperty("code").GetString());
        Assert.DoesNotContain("server.unexpected_error", root.GetRawText());
        Assert.Equal("application/problem+json", httpContext.Response.ContentType);
        Assert.Contains(LogLevel.Warning, logger.Entries.Select(entry => entry.Level));
        Assert.DoesNotContain(LogLevel.Error, logger.Entries.Select(entry => entry.Level));
    }

    [Fact]
    public async Task TryHandleAsync_DefaultBadHttpRequestException_WritesClientSafeProblemDetails()
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, _, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());
        var exception = new BadHttpRequestException(
            "Required parameter \"Guid resourceId\" was not provided from query string");

        var handled = await handler.TryHandleAsync(httpContext, exception, CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status400BadRequest, httpContext.Response.StatusCode);
        using var document = await ReadProblemDetailsAsync(httpContext);
        var root = document.RootElement;
        Assert.Equal(exception.Message, root.GetProperty("detail").GetString());
        Assert.Equal("request.bad_request", root.GetProperty("code").GetString());
        Assert.DoesNotContain("server.unexpected_error", root.GetRawText());
    }

    [Fact]
    public async Task TryHandleAsync_BadHttpRequestException_DoesNotExposeInnerExceptionDetails()
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, _, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());
        var exception = new BadHttpRequestException(
            "Client-safe request detail.",
            StatusCodes.Status400BadRequest,
            new InvalidOperationException("Private server failure detail."));

        await handler.TryHandleAsync(httpContext, exception, CancellationToken.None);

        using var document = await ReadProblemDetailsAsync(httpContext);
        var body = document.RootElement.GetRawText();
        Assert.Equal("Client-safe request detail.", document.RootElement.GetProperty("detail").GetString());
        Assert.DoesNotContain("Private server failure detail.", body);
        Assert.DoesNotContain(nameof(InvalidOperationException), body);
        Assert.DoesNotContain(" at ", body);
    }

    [Fact]
    public async Task TryHandleAsync_BadHttpRequestExceptionWith499_UsesReasonPhraseTitle()
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, _, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());

        await handler.TryHandleAsync(
            httpContext,
            new BadHttpRequestException("Unusual client error.", 499),
            CancellationToken.None);

        using var document = await ReadProblemDetailsAsync(httpContext);
        Assert.Equal("Client Closed Request", document.RootElement.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status503ServiceUnavailable, StatusCodes.Status400BadRequest)]
    public async Task TryHandleAsync_BadHttpRequestException_LogsWarningWithRequestAndResolvedStatus(
        int inputStatusCode,
        int expectedStatusCode)
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, logger, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());

        await handler.TryHandleAsync(
            httpContext,
            new BadHttpRequestException("Invalid request.", inputStatusCode),
            CancellationToken.None);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("GET", entry.Message);
        Assert.Contains("/api/availability/slots", entry.Message);
        Assert.Contains(entry.State, item => item.Key == "StatusCode" && Equals(item.Value, expectedStatusCode));
        Assert.Contains(entry.State, item => item.Key == "ErrorCode" && Equals(item.Value, "request.bad_request"));
        Assert.DoesNotContain(LogLevel.Error, logger.Entries.Select(log => log.Level));
    }

    [Fact]
    public async Task TryHandleAsync_ResponseAlreadyStarted_ReturnsFalseWithoutMutatingResponse()
    {
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var logger = new TestLogger();
        var handler = new GlobalExceptionHandler(problemDetailsService, logger);
        var httpContext = CreateHttpContext();
        var responseFeature = new StartedHttpResponseFeature();
        httpContext.Features.Set<IHttpResponseFeature>(responseFeature);

        var handled = await handler.TryHandleAsync(
            httpContext,
            new BadHttpRequestException("Invalid request."),
            CancellationToken.None);

        Assert.False(handled);
        Assert.Equal(StatusCodes.Status200OK, responseFeature.StatusCode);
        Assert.Empty(problemDetailsService.ReceivedCalls());
        Assert.Contains(LogLevel.Warning, logger.Entries.Select(entry => entry.Level));
    }

    [Fact]
    public async Task TryHandleAsync_UnexpectedException_ReturnsInternalServerError()
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, logger, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());
        httpContext.Request.Path = "/api/availability/slots\r\nInjected: true";

        var handled = await handler.TryHandleAsync(
            httpContext,
            new InvalidOperationException("Unexpected failure.\r\nInjected: true"),
            CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(StatusCodes.Status500InternalServerError, httpContext.Response.StatusCode);
        using var document = await ReadProblemDetailsAsync(httpContext);
        Assert.Equal("server.unexpected_error", document.RootElement.GetProperty("code").GetString());
        Assert.Equal("An unexpected error occurred while processing your request.",
            document.RootElement.GetProperty("detail").GetString());
        Assert.Contains(LogLevel.Error, logger.Entries.Select(entry => entry.Level));

        var logEntry = Assert.Single(logger.Entries);
        Assert.Null(logEntry.Exception);
        Assert.DoesNotContain('\r', logEntry.Message);
        Assert.DoesNotContain('\n', logEntry.Message);
        Assert.Contains("Injected: true", logEntry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryHandleAsync_DomainException_SanitizesWarningLogValues()
    {
        using var services = CreateProblemDetailsServiceProvider();
        var (handler, logger, httpContext) = CreateHandler(services.GetRequiredService<IProblemDetailsService>());
        httpContext.Request.Method = "GET\r\nInjected: true";
        httpContext.Request.Path = "/api/availability/slots\r\nInjected: true";

        await handler.TryHandleAsync(
            httpContext,
            new DomainException("booking.test", "Invalid input.\r\nInjected: true"),
            CancellationToken.None);

        var logEntry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, logEntry.Level);
        Assert.Null(logEntry.Exception);
        Assert.DoesNotContain('\r', logEntry.Message);
        Assert.DoesNotContain('\n', logEntry.Message);
        Assert.Contains("GET  Injected: true", logEntry.Message, StringComparison.Ordinal);
        Assert.Contains("/api/availability/slots  Injected: true", logEntry.Message, StringComparison.Ordinal);
        Assert.Contains("Invalid input.  Injected: true", logEntry.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider CreateProblemDetailsServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                context.ProblemDetails.Instance =
                    $"{context.HttpContext.Request.Method} {context.HttpContext.Request.Path}";
                context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
            };
        });

        return services.BuildServiceProvider();
    }

    private static (GlobalExceptionHandler Handler, TestLogger Logger, DefaultHttpContext HttpContext) CreateHandler(
        IProblemDetailsService problemDetailsService)
    {
        var logger = new TestLogger();
        var handler = new GlobalExceptionHandler(problemDetailsService, logger);
        return (handler, logger, CreateHttpContext());
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Path = "/api/availability/slots";
        httpContext.Request.Headers.Accept = "application/problem+json";
        httpContext.Response.Body = new MemoryStream();
        return httpContext;
    }

    private static async Task<JsonDocument> ReadProblemDetailsAsync(DefaultHttpContext httpContext)
    {
        httpContext.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(httpContext.Response.Body);
    }

    private sealed class StartedHttpResponseFeature : IHttpResponseFeature
    {
        public int StatusCode
        {
            get => StatusCodes.Status200OK;
            set => throw new InvalidOperationException("The response has already started.");
        }

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted => true;

        public void OnStarting(Func<object, Task> callback, object state)
        {
        }

        public void OnCompleted(Func<object, Task> callback, object state)
        {
        }
    }

    private sealed record LogEntry(
        LogLevel Level,
        string Message,
        IReadOnlyList<KeyValuePair<string, object?>> State,
        Exception? Exception);

    private sealed class TestLogger : ILogger<GlobalExceptionHandler>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var structuredState = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToArray()
                : [];
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), structuredState, exception));
        }
    }
}