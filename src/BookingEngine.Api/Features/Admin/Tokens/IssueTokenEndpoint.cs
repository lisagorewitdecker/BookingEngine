using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using FluentValidation;

namespace BookingEngine.Api.Features.Admin.Tokens;

public sealed record IssueTokenRequest(Guid UserId, int LifetimeMinutes = 60);

public sealed record IssueTokenResponse(
    string AccessToken,
    string TokenType,
    DateTime ExpiresAtUtc,
    Guid UserId,
    Guid TenantId,
    string Role);

public sealed class IssueTokenValidator : AbstractValidator<IssueTokenRequest>
{
    public IssueTokenValidator()
    {
        RuleFor(request => request.UserId)
            .NotEmpty();

        RuleFor(request => request.LifetimeMinutes)
            .InclusiveBetween(1, 1440);
    }
}

public static class IssueTokenEndpoint
{
    public static RouteGroupBuilder MapIssueTokenEndpoint(this RouteGroupBuilder group)
    {
        group.MapPost("/tokens", HandleAsync)
            .WithName("IssueTenantToken")
            .Produces<IssueTokenResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return group;
    }

    private static async Task<IResult> HandleAsync(
        Guid tenantId,
        IssueTokenRequest request,
        IValidator<IssueTokenRequest> validator,
        ITenantMembershipService membershipService,
        TenantTokenIssuer tokenIssuer,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        var role = await membershipService.GetActiveMembershipRoleAsync(tenantId, request.UserId, cancellationToken);
        if (role is null)
        {
            return Results.NotFound();
        }

        if (!tokenIssuer.CanIssueTokens)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Token signing is not configured.");
        }

        var issuedToken = tokenIssuer.Issue(
            request.UserId,
            tenantId,
            role,
            TimeSpan.FromMinutes(request.LifetimeMinutes));

        loggerFactory.CreateLogger("BookingEngine.Api.Admin")
            .LogInformation("Issued tenant token for user {UserId} in tenant {TenantId}", request.UserId, tenantId);

        return Results.Ok(new IssueTokenResponse(
            issuedToken.AccessToken,
            "Bearer",
            issuedToken.ExpiresAtUtc,
            request.UserId,
            tenantId,
            role));
    }
}