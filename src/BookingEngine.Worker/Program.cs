using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Worker;
using BookingEngine.Worker.Outbox;

var builder = Host.CreateApplicationBuilder(args);

// Log configuration at startup for diagnostics
DiagnosticHelper.LogConfigurationAtStartup(builder.Configuration);

// Add Aspire ServiceDefaults
builder.AddServiceDefaults();

// Register background tenant context (allows DbContext construction without HTTP context)
builder.Services.AddSingleton<ITenantContext, BackgroundOutboxTenantContext>();
builder.Services.AddSingleton(TimeProvider.System);

// Get connection string from Aspire configuration
var connectionString = builder.Configuration.GetConnectionString("bookingdb") 
    ?? throw new InvalidOperationException("Connection string 'bookingdb' not found");

// Register DbContext as scoped with the shared transient retry policy
builder.Services.AddWorkerDbContext(connectionString);

// Configure OutboxProcessorWorker options
builder.Services
    .AddOptions<OutboxWorkerOptions>()
    .Bind(builder.Configuration.GetSection(OutboxWorkerOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddSingleton(serviceProvider => new OutboxWorkerHeartbeat(
    builder.Configuration[$"{OutboxWorkerOptions.SectionName}:HeartbeatFilePath"],
    serviceProvider.GetRequiredService<TimeProvider>(),
    serviceProvider.GetRequiredService<ILogger<OutboxWorkerHeartbeat>>()));

// Register HTTP client for Worker to call API broadcast endpoint
builder.Services.AddInternalOutboxBroadcastClient(builder.Configuration);

// Configure logging to include Debug level
builder.Logging
    .SetMinimumLevel(LogLevel.Debug)
    .AddConsole();

// Add BackgroundService
builder.Services.AddHostedService<OutboxProcessorWorker>();

var host = builder.Build();

await host.RunAsync();

// Expose Program class for potential test factories
public partial class Program;