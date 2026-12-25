var builder = DistributedApplication.CreateBuilder(args);
var internalBroadcastKey = builder.AddParameter("internal-broadcast-api-key", secret: true);
var dataProtectionCertificate = builder.AddParameter("dataprotection-certificate", secret: true);

var postgresServer = builder.AddPostgres("postgres")
    .WithDataVolume("bookingengine-postgres-data")
    .WithLifetime(ContainerLifetime.Persistent);
var postgres = postgresServer
    .AddDatabase("bookingdb");
var redis = builder.AddRedis("redis")
    .WithLifetime(ContainerLifetime.Persistent);

var apiResource = builder.AddProject<Projects.BookingEngine_Api>("api")
    .WithReference(postgres)
    .WithReference(redis)
    .WithEndpoint(
        name: "https",
        scheme: "https",
        isExternal: false)
    .WithUrlForEndpoint("https", _ => new ResourceUrlAnnotation
    {
        Url = "/dashboard/",
        DisplayText = "Tenant dashboard"
    })
    // The booking page needs tenantId and resourceId query parameters, so open it from a
    // resource's "Open booking page" link in the tenant dashboard instead of a bare /booking/ URL.
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("InternalBroadcast__ApiKey", internalBroadcastKey)
    .WithEnvironment("DataProtection__CertificateBase64", dataProtectionCertificate)
    .WithHttpHealthCheck("/health")
    .WaitFor(postgres)
    .WaitFor(redis);

// Local runs only: let the booking page connect to the hub with unsigned development tokens.
// The API rejects this flag outside Development, and it is never written into published manifests.
if (builder.ExecutionContext.IsRunMode)
{
    apiResource.WithEnvironment("Auth__AllowUnsignedDevTokens", "true");
}

// The API applies database migrations before its health check succeeds, so the worker waits for the API.
builder.AddProject<Projects.BookingEngine_Worker>("worker")
    .WithReference(postgres)
    .WithReference(apiResource)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("InternalBroadcast__ApiKey", internalBroadcastKey)
    .WaitFor(postgres)
    .WaitFor(apiResource);

builder.Build().Run();
