using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Common.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace BookingEngine.IntegrationTests;

public sealed class DevelopmentHubAuthenticationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("bookingdb")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _factory = CreateDevelopmentFactory();

        _ = _factory.Services;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task DevelopmentHub_RejectsAnonymousNegotiation_AndAcceptsUnsignedDevelopmentToken()
    {
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var anonymousClient = _factory.CreateClient();
        using var anonymousRequest = new HttpRequestMessage(
            HttpMethod.Post,
            "/hubs/bookings/negotiate?negotiateVersion=1");
        using var anonymousResponse = await anonymousClient.SendAsync(anonymousRequest, cancellationSource.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        Guid tenantId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            tenantId = await dbContext.Tenants.Select(tenant => tenant.Id).FirstAsync(cancellationSource.Token);
            var developmentRole = await dbContext.TenantMemberships
                .IgnoreQueryFilters()
                .Where(membership => membership.TenantId == tenantId && membership.UserId == DevelopmentIdentity.UserId)
                .Select(membership => membership.Role)
                .SingleOrDefaultAsync(cancellationSource.Token);
            Assert.Equal("Admin", developmentRole);
        }

        var token = CreateUnsignedDevelopmentToken(tenantId);
        var developmentPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", DevelopmentIdentity.UserIdString),
            new Claim("tenant_id", tenantId.ToString()),
            new Claim("role", "Admin")
        ], "development-test"));
        await using var authorizationScope = _factory.Services.CreateAsyncScope();
        var authorizationService = authorizationScope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var authorizationResult = await authorizationService.AuthorizeAsync(
            developmentPrincipal,
            tenantId,
            AuthorizationPolicies.TenantMember);
        Assert.True(
            authorizationResult.Succeeded,
            string.Join(", ", authorizationResult.Failure?.FailureReasons.Select(reason => reason.Message) ?? Enumerable.Empty<string>()));

        await using (var repeatedFactory = CreateDevelopmentFactory())
        {
            _ = repeatedFactory.Services;
            await using var repeatedScope = repeatedFactory.Services.CreateAsyncScope();
            var repeatedDbContext = repeatedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var memberCount = await repeatedDbContext.TenantMemberships
                .IgnoreQueryFilters()
                .CountAsync(
                    membership => membership.TenantId == tenantId && membership.UserId == DevelopmentIdentity.UserId,
                    cancellationSource.Token);
            Assert.Equal(1, memberCount);
        }

        var hubUrl = new Uri(_factory.Server.BaseAddress, $"/hubs/bookings?tenantId={tenantId}");
        await using var connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();

        await connection.StartAsync(cancellationSource.Token);
        await connection.InvokeAsync(
            "JoinTenantGroup",
            tenantId.ToString(),
            cancellationSource.Token);

        Assert.Equal(HubConnectionState.Connected, connection.State);

        var nonMemberToken = CreateUnsignedToken(tenantId, Guid.NewGuid());
        await using var nonMemberConnection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/bookings"), options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(nonMemberToken);
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();
        await nonMemberConnection.StartAsync(cancellationSource.Token);

        await Assert.ThrowsAsync<HubException>(() => nonMemberConnection.InvokeAsync(
            "JoinTenantGroup",
            tenantId.ToString(),
            cancellationSource.Token));
    }

    private static string CreateUnsignedDevelopmentToken(Guid tenantId)
        => CreateUnsignedToken(tenantId, DevelopmentIdentity.UserId);

    private WebApplicationFactory<Program> CreateDevelopmentFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Auth:AllowUnsignedDevTokens", "true");
            builder.UseSetting("ConnectionStrings:bookingdb", _postgres.GetConnectionString());
        });

    private static string CreateUnsignedToken(Guid tenantId, Guid userId)
    {
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "none", typ = "JWT" }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = userId,
            tenant_id = tenantId,
            role = "Admin",
            exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
        }));

        return $"{header}.{payload}.";
    }

    private static string Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}