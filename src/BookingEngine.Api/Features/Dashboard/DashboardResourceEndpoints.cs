using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Admin.Resources;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Dashboard;

public sealed class UpdateResourceValidator : AbstractValidator<UpdateResourceRequest>
{
    public UpdateResourceValidator()
    {
        ResourceRequestValidationRules.Apply(
            RuleFor(request => request.Name),
            RuleFor(request => request.ResourceType),
            RuleFor(request => request.Capacity),
            RuleFor(request => request.BufferMinutesAfter));
    }
}

public static class DashboardResourceEndpoints
{
    public static async Task<IResult> CreateResourceAsync(
        CreateResourceRequest request,
        IValidator<CreateResourceRequest> validator,
        ITenantContext tenantContext,
        AppDbContext dbContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is not { } tenantId)
        {
            return Results.BadRequest();
        }

        var resource = await CreateResourceEndpoint.CreateAndPersistAsync(
            tenantId,
            request,
            validator,
            dbContext,
            loggerFactory,
            cancellationToken);
        var response = new CreateResourceResponse(
            resource.Id,
            resource.TenantId,
            resource.Name,
            resource.ResourceType,
            resource.Capacity,
            resource.BufferMinutesAfter);

        return Results.Created($"/api/dashboard/resources/{resource.Id}", response);
    }

    public static Task<IResult> ReplaceAvailabilityAsync(
        Guid resourceId,
        ReplaceAvailabilityRequest request,
        IValidator<ReplaceAvailabilityRequest> validator,
        ITenantContext tenantContext,
        AppDbContext dbContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is not { } tenantId)
        {
            return Task.FromResult<IResult>(Results.BadRequest());
        }

        return ReplaceAvailabilityEndpoint.ReplaceAvailabilityAsync(
            tenantId,
            resourceId,
            request,
            validator,
            dbContext,
            loggerFactory,
            cancellationToken);
    }

    public static async Task<IResult> UpdateResourceAsync(
        Guid resourceId,
        UpdateResourceRequest request,
        IValidator<UpdateResourceRequest> validator,
        AppDbContext dbContext,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        var resource = await dbContext.Resources
            .SingleOrDefaultAsync(candidate => candidate.Id == resourceId, cancellationToken);
        if (resource is null)
        {
            return Results.NotFound();
        }

        resource.Update(request.Name, request.ResourceType, request.Capacity, request.BufferMinutesAfter);
        if (request.IsActive)
        {
            resource.Activate();
        }
        else
        {
            resource.Deactivate();
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        var availability = await dbContext.AvailabilitySchedules.AsNoTracking()
            .Where(schedule => schedule.ResourceId == resourceId)
            .OrderBy(schedule => schedule.DayOfWeek)
            .ThenBy(schedule => schedule.StartLocalTime)
            .Select(schedule => new AvailabilityWindowRequest(
                schedule.DayOfWeek,
                schedule.StartLocalTime,
                schedule.EndLocalTime))
            .ToListAsync(cancellationToken);

        return Results.Ok(new DashboardResourceResponse(
            resource.Id,
            resource.Name,
            resource.ResourceType.ToString(),
            resource.Capacity,
            resource.BufferMinutesAfter,
            resource.IsActive,
            availability));
    }
}