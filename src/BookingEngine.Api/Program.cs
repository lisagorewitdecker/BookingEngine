using BookingEngine.Api.Common.Authentication;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Common.DataProtection;
using BookingEngine.Api.Common.Exceptions;
using BookingEngine.Api.Common.Health;
using BookingEngine.Api.Common.Http;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Persistence.Interceptors;
using BookingEngine.Api.Common.RateLimiting;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Api.Features.Admin;
using BookingEngine.Api.Features.Dashboard;
using BookingEngine.Api.Features.Availability.GetAvailableSlots;
using BookingEngine.Api.Features.Bookings;
using BookingEngine.Api.Features.Outbox;
using BookingEngine.Api.Hubs;
using FluentValidation;
using Microsoft.AspNetCore.Rewrite;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// Configure Kestrel with explicit HTTPS settings for development stability
builder.WebHost.ConfigureKestrel(kestrelOptions =>
{
    kestrelOptions.ConfigureHttpsDefaults(httpsOptions =>
    {
        httpsOptions.AllowAnyClientCertificate();
    });

    // On macOS with .NET 11, Kestrel's HTTP/2 GOAWAY write races the client's TLS close and every closed
    // connection is logged as "Unexpected exception in TimingPipeFlusher.FlushAsync". HTTP/1.1 is unaffected.
    if (builder.Environment.IsDevelopment() && OperatingSystem.IsMacOS())
    {
        kestrelOptions.ConfigureEndpointDefaults(listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1;
        });
    }
});

// 1. Aspire ServiceDefaults (OpenTelemetry, health checks, resilience)
builder.AddServiceDefaults();

// 2. API & RFC 9457 ProblemDetails Error Handling
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
    {
        context.ProblemDetails.Instance = $"{context.HttpContext.Request.Method} {context.HttpContext.Request.Path}";
        context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
    };
});
builder.Services.AddBookingEngineRateLimiting();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddOpenApi();
var signalRBuilder = builder.Services.AddSignalR();
var redisConnectionString = builder.Configuration.GetConnectionString("redis")
    ?? builder.Configuration.GetConnectionString("Redis")
    ?? builder.Configuration["Redis:ConnectionString"];
builder.Services.AddBookingEngineDataProtection(builder.Configuration, redisConnectionString);

if (!string.IsNullOrWhiteSpace(redisConnectionString))
{
    signalRBuilder.AddStackExchangeRedis(redisConnectionString, options =>
    {
        options.Configuration.ChannelPrefix = RedisChannel.Literal("BookingEngine");
        options.Configuration.AbortOnConnectFail = false;
    });
}

// 3. Authentication & Authorization
// JWT Bearer with strict validation (signature, issuer, audience, lifetime). Unsigned tokens are accepted only
// in Development with Auth:AllowUnsignedDevTokens=true; any other combination fails validation at startup.
builder.Services.AddBookingEngineAuthentication();

builder.Services.AddTenantAuthorization();

builder.Services.AddOptions<AdminApiOptions>()
    .BindConfiguration(AdminApiOptions.SectionName)
    .Validate(
        options => AdminApiOptions.HasValidApiKeyLength(options.ApiKey),
        "Admin:ApiKey must be at least 32 UTF-8 bytes when configured.")
    .ValidateOnStart();
builder.Services.AddAdminFeatures();

// 4. Core Services, Multi-Tenancy & Validation
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContext, TenantContext>();
builder.Services.AddScoped<ITenantMembershipService, TenantMembershipService>();
builder.Services.AddValidatorsFromAssemblyContaining<Program>();

// 5. Persistence (PostgreSQL + Outbox Interceptor + snake_case naming)
builder.Services.AddSingleton<ConvertDomainEventsToOutboxMessagesInterceptor>();

// Get connection string from Aspire
var connectionString = builder.Configuration.GetConnectionString("bookingdb") 
    ?? throw new InvalidOperationException("Connection string 'bookingdb' not found");

builder.Services.AddBookingEngineHealthChecks(connectionString, redisConnectionString);

// Register a factory for consumers that need independent contexts outside request scopes.
builder.Services.AddDbContextFactory<AppDbContext>(options =>
{
    options
        .UseNpgsqlWithBookingEngineRetries(connectionString)
        .UseSnakeCaseNamingConvention()
        .AddInterceptors(new ConvertDomainEventsToOutboxMessagesInterceptor());
});

// Register DbContext as scoped with custom options to avoid pooling issues with scoped ITenantContext dependency
builder.Services.AddScoped<AppDbContext>(provider =>
{
    var interceptor = provider.GetRequiredService<ConvertDomainEventsToOutboxMessagesInterceptor>();
    var tenantContext = provider.GetRequiredService<ITenantContext>();
    
    var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
    optionsBuilder
        .UseNpgsqlWithBookingEngineRetries(connectionString)
        .UseSnakeCaseNamingConvention()
        .AddInterceptors(interceptor);
    
    return new AppDbContext(optionsBuilder.Options, tenantContext);
});

// 6. Register Vertical Slice Handlers
builder.Services.AddBookingFeatures();

var app = builder.Build();

app.Logger.LogInformation("WebApplication built successfully");

// Fail fast on invalid options (e.g. authentication settings) before touching the database or serving traffic
await app.Services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(app.Lifetime.ApplicationStopping);

// 7. Apply EF Core Migrations (default: Development only; Database:ApplyMigrationsOnStartup overrides).
//    Test data is only ever seeded in Development.
var applyMigrationsOnStartup = app.Configuration.GetValue<bool?>("Database:ApplyMigrationsOnStartup")
    ?? app.Environment.IsDevelopment();

if (applyMigrationsOnStartup)
{
    app.Logger.LogInformation("🔄 Applying EF Core migrations...");
    try
    {
        await app.ApplyMigrationsAsync(seedTestData: app.Environment.IsDevelopment());
        app.Logger.LogInformation("✅ EF Core migrations applied successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "❌ Failed to apply migrations");
        throw;
    }
}

if (app.Environment.IsDevelopment())
{
    app.Logger.LogInformation("📱 Mapping OpenAPI...");
    try
    {
        app.MapOpenApi();
        app.Logger.LogInformation("✅ OpenAPI mapped successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "❌ Failed to map OpenAPI");
        throw;
    }
}

// 8. HTTP Request Pipeline
app.Logger.LogInformation("🔧 Configuring HTTP request pipeline...");
app.UseExceptionHandler();
app.UseHttpsRedirectionWhenAvailable();
// The booking page lives at /booking/; redirect the plural path before tenant resolution, keeping the query string.
app.UseRewriter(new RewriteOptions().AddRedirect("(?i)^bookings/?$", "booking/"));
app.UseDefaultFiles();
app.UseStaticFiles();

// Add Authentication & Authorization middleware before SignalR hub mapping
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.Logger.LogInformation("🏢 Registering TenantResolutionMiddleware...");
app.UseMiddleware<TenantResolutionMiddleware>();

// 9. Map Aspire Health Checks, SignalR Hub & Vertical Slice Endpoints
app.Logger.LogInformation("❤️  Mapping health checks and diagnostics...");
try
{
    app.MapDefaultEndpoints();
    app.MapGet("/", () => Results.Redirect("/dashboard/")).ExcludeFromDescription();
    app.Logger.LogInformation("✅ Health checks mapped");
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "❌ Failed to map health checks");
    throw;
}

app.Logger.LogInformation("📡 Mapping SignalR hub at /hubs/bookings...");
try
{
    app.MapHub<BookingsHub>("/hubs/bookings", options =>
    {
        options.CloseOnAuthenticationExpiration = true;
    });
    app.Logger.LogInformation("✅ SignalR hub mapped");
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "❌ Failed to map SignalR hub");
    throw;
}

app.Logger.LogInformation("🌐 Mapping API endpoints...");
try
{
    var apiGroup = app.MapGroup("/api")
        .RequireTenant();

    apiGroup.MapGetAvailableSlotsEndpoint();
    app.Logger.LogInformation("  ✅ GetAvailableSlots endpoint mapped");
    
    apiGroup.MapBookingEndpoints();
    app.Logger.LogInformation("  ✅ Booking endpoints mapped");

    apiGroup.MapDashboardEndpoints();
    app.Logger.LogInformation("  ✅ Dashboard endpoints mapped");
    
    // Map internal outbox broadcast endpoint (for Worker to push events to SignalR clients)
    app.MapOutboxBroadcastEndpoints();
    app.Logger.LogInformation("  ✅ Outbox broadcast endpoint mapped");

    app.MapAdminEndpoints();
    app.Logger.LogInformation("  ✅ Admin provisioning endpoints mapped");
    
    app.Logger.LogInformation("✅ All API endpoints mapped successfully");
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "❌ Failed to map API endpoints");
    throw;
}

app.Logger.LogInformation("🚀 Starting web server with app.Run()...");
app.Run();
app.Logger.LogInformation("⏹️  app.Run() returned (server stopped)");

// Expose Program class for WebApplicationFactory<Program> in IntegrationTests
public partial class Program;
