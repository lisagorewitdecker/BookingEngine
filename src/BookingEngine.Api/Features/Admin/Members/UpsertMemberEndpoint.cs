using BookingEngine.Api.Common.Authorization;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Admin.Members;

public sealed record UpsertMemberRequest(Guid? UserId, string Role, bool IsActive = true);

public sealed record UpsertMemberResponse(Guid UserId, Guid TenantId, string Role, bool IsActive);

public sealed class UpsertMemberValidator : AbstractValidator<UpsertMemberRequest>
{
    public UpsertMemberValidator()
    {
        RuleFor(request => request.UserId)
            .Must(userId => userId is null || userId != Guid.Empty)
            .WithMessage("UserId must be a non-empty GUID when supplied.");

        RuleFor(request => request.Role)
            .Must(role => role is TenantRoles.Admin or TenantRoles.Member)
            .WithMessage("Role must be Admin or Member.");
    }
}

public static class UpsertMemberEndpoint
{
    public static RouteGroupBuilder MapUpsertMemberEndpoint(this RouteGroupBuilder group)
    {
        group.MapPost("/members", HandleAsync)
            .WithName("UpsertTenantMember")
            .Produces<UpsertMemberResponse>(StatusCodes.Status200OK)
            .Produces<UpsertMemberResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> HandleAsync(
        Guid tenantId,
        UpsertMemberRequest request,
        IValidator<UpsertMemberRequest> validator,
        AppDbContext dbContext,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        var userId = request.UserId ?? Guid.NewGuid();
        var membership = await dbContext.TenantMemberships
            .SingleOrDefaultAsync(
                candidate => candidate.TenantId == tenantId && candidate.UserId == userId,
                cancellationToken);
        var created = membership is null;

        if (membership is null)
        {
            membership = new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = tenantId,
                CreatedAtUtc = timeProvider.GetUtcNow().UtcDateTime
            };
            dbContext.TenantMemberships.Add(membership);
        }

        membership.Role = request.Role;
        membership.IsActive = request.IsActive;
        await dbContext.SaveChangesAsync(cancellationToken);

        loggerFactory.CreateLogger("BookingEngine.Api.Admin")
            .LogInformation("Upserted member {UserId} for tenant {TenantId}", userId, tenantId);

        var response = new UpsertMemberResponse(userId, tenantId, membership.Role, membership.IsActive);
        return created
            ? Results.Created($"/admin/tenants/{tenantId}/members/{userId}", response)
            : Results.Ok(response);
    }
}