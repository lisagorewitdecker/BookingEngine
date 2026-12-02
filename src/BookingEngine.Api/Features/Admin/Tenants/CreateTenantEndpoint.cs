using System.Text.RegularExpressions;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using FluentValidation;

namespace BookingEngine.Api.Features.Admin.Tenants;

public sealed record CreateTenantRequest(string Name, string Slug, string IanaTimezone);

public sealed record CreateTenantResponse(
    Guid TenantId,
    string Name,
    string Slug,
    string IanaTimezone,
    DateTime CreatedAtUtc);

public sealed class CreateTenantValidator : AbstractValidator<CreateTenantRequest>
{
    private static readonly Regex SlugPattern = new("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled);

    public CreateTenantValidator()
    {
        RuleFor(request => request.Name)
            .NotEmpty()
            .MaximumLength(120);

        RuleFor(request => request.Slug)
            .NotEmpty()
            .MaximumLength(60)
            .Must(slug => !string.IsNullOrEmpty(slug) && SlugPattern.IsMatch(slug))
            .WithMessage("Slug must contain lowercase letters, numbers, and single hyphens between segments.");

        RuleFor(request => request.IanaTimezone)
            .NotEmpty()
            .Must(timezone => !string.IsNullOrWhiteSpace(timezone) && IsKnownTimezone(timezone))
            .WithMessage("IanaTimezone must be a known IANA timezone.");
    }

    private static bool IsKnownTimezone(string timezone)
    {
        if (!TimeZoneInfo.TryConvertIanaIdToWindowsId(timezone, out _))
        {
            return false;
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }
}

public static class CreateTenantEndpoint
{
    public static RouteGroupBuilder MapCreateTenantEndpoint(this RouteGroupBuilder group)
    {
        group.MapPost("/tenants", HandleAsync)
            .WithName("CreateTenant")
            .Produces<CreateTenantResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return group;
    }

    private static async Task<IResult> HandleAsync(
        CreateTenantRequest request,
        IValidator<CreateTenantRequest> validator,
        AppDbContext dbContext,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        var tenant = Tenant.Create(
            request.Name,
            request.Slug,
            request.IanaTimezone,
            timeProvider.GetUtcNow().UtcDateTime);

        dbContext.Tenants.Add(tenant);
        await dbContext.SaveChangesAsync(cancellationToken);
        loggerFactory.CreateLogger("BookingEngine.Api.Admin")
            .LogInformation("Created tenant {TenantId}", tenant.Id);

        var response = new CreateTenantResponse(
            tenant.Id,
            tenant.Name,
            tenant.Slug,
            tenant.IanaTimezone,
            tenant.CreatedAtUtc);

        return Results.Created($"/admin/tenants/{tenant.Id}", response);
    }
}