using System.Text.Json.Serialization;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Features.Admin.Availability;

public sealed record ReplaceAvailabilityRequest(IReadOnlyList<AvailabilityWindowRequest> Windows);

public sealed record AvailabilityWindowRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))] DayOfWeek DayOfWeek,
    TimeOnly StartLocalTime,
    TimeOnly EndLocalTime);

public sealed record ReplaceAvailabilityResponse(Guid ResourceId, IReadOnlyList<AvailabilityWindowRequest> Windows);

public sealed class AvailabilityWindowValidator : AbstractValidator<AvailabilityWindowRequest>
{
    public AvailabilityWindowValidator()
    {
        RuleFor(window => window.DayOfWeek)
            .IsInEnum();

        RuleFor(window => window.EndLocalTime)
            .GreaterThan(window => window.StartLocalTime)
            .WithMessage("EndLocalTime must be after StartLocalTime.");
    }
}

public sealed class ReplaceAvailabilityValidator : AbstractValidator<ReplaceAvailabilityRequest>
{
    public ReplaceAvailabilityValidator()
    {
        RuleFor(request => request.Windows)
            .NotNull()
            .Must(HasNoOverlappingWindows)
            .WithMessage("Availability windows must not overlap on the same day.");

        RuleForEach(request => request.Windows)
            .SetValidator(new AvailabilityWindowValidator());
    }

    private static bool HasNoOverlappingWindows(IReadOnlyList<AvailabilityWindowRequest>? windows)
    {
        if (windows is null)
        {
            return true;
        }

        foreach (var dayWindows in windows.GroupBy(window => window.DayOfWeek))
        {
            var ordered = dayWindows.OrderBy(window => window.StartLocalTime).ToArray();
            for (var index = 1; index < ordered.Length; index++)
            {
                if (ordered[index].StartLocalTime < ordered[index - 1].EndLocalTime)
                {
                    return false;
                }
            }
        }

        return true;
    }
}

public static class ReplaceAvailabilityEndpoint
{
    public static RouteGroupBuilder MapReplaceAvailabilityEndpoint(this RouteGroupBuilder group)
    {
        group.MapPut("/resources/{resourceId:guid}/availability", HandleAsync)
            .WithName("ReplaceResourceAvailability")
            .Produces<ReplaceAvailabilityResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> HandleAsync(
        Guid tenantId,
        Guid resourceId,
        ReplaceAvailabilityRequest request,
        IValidator<ReplaceAvailabilityRequest> validator,
        AppDbContext dbContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        return await ReplaceAvailabilityAsync(tenantId, resourceId, request, validator, dbContext, loggerFactory, cancellationToken);
    }

    internal static async Task<IResult> ReplaceAvailabilityAsync(Guid tenantId, Guid resourceId, ReplaceAvailabilityRequest request,
        IValidator<ReplaceAvailabilityRequest> validator, AppDbContext dbContext, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        var resourceExists = await dbContext.Resources
            .AsNoTracking()
            .AnyAsync(resource => resource.Id == resourceId, cancellationToken);
        if (!resourceExists)
        {
            return Results.NotFound();
        }

        var schedules = request.Windows
            .Select(window => AvailabilitySchedule.Create(
                tenantId,
                resourceId,
                window.DayOfWeek,
                window.StartLocalTime,
                window.EndLocalTime))
            .ToArray();

        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async ct =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            await dbContext.AvailabilitySchedules
                .Where(schedule => schedule.ResourceId == resourceId)
                .ExecuteDeleteAsync(ct);

            dbContext.AvailabilitySchedules.AddRange(schedules);
            await dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken);
        dbContext.ChangeTracker.AcceptAllChanges();

        loggerFactory.CreateLogger("BookingEngine.Api.Admin").LogInformation(
            "Replaced availability for resource {ResourceId} in tenant {TenantId} with {WindowCount} windows",
            resourceId,
            tenantId,
            schedules.Length);

        return Results.Ok(new ReplaceAvailabilityResponse(resourceId, request.Windows));
    }
}