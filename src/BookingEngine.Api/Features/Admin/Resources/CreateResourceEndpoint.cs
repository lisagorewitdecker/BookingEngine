using System.Text.Json.Serialization;
using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using FluentValidation;

namespace BookingEngine.Api.Features.Admin.Resources;

public sealed record CreateResourceRequest(
    string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ResourceType>))] ResourceType ResourceType,
    int Capacity = 1,
    int BufferMinutesAfter = 0);

public sealed record CreateResourceResponse(
    Guid ResourceId,
    Guid TenantId,
    string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ResourceType>))] ResourceType ResourceType,
    int Capacity,
    int BufferMinutesAfter);

public sealed class CreateResourceValidator : AbstractValidator<CreateResourceRequest>
{
    public CreateResourceValidator()
    {
        ResourceRequestValidationRules.Apply(
            RuleFor(request => request.Name),
            RuleFor(request => request.ResourceType),
            RuleFor(request => request.Capacity),
            RuleFor(request => request.BufferMinutesAfter));
    }
}

internal static class ResourceRequestValidationRules
{
    public static void Apply<T>(
        IRuleBuilderInitial<T, string> name,
        IRuleBuilderInitial<T, ResourceType> resourceType,
        IRuleBuilderInitial<T, int> capacity,
        IRuleBuilderInitial<T, int> bufferMinutesAfter)
    {
        name.NotEmpty().MaximumLength(120);
        resourceType.IsInEnum();
        capacity.GreaterThanOrEqualTo(1);
        bufferMinutesAfter.GreaterThanOrEqualTo(0);
    }
}

public static class CreateResourceEndpoint
{
    public static RouteGroupBuilder MapCreateResourceEndpoint(this RouteGroupBuilder group)
    {
        group.MapPost("/resources", HandleAsync)
            .WithName("CreateTenantResource")
            .Produces<CreateResourceResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> HandleAsync(
        Guid tenantId,
        CreateResourceRequest request,
        IValidator<CreateResourceRequest> validator,
        AppDbContext dbContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var resource = await CreateAndPersistAsync(tenantId, request, validator, dbContext, loggerFactory, cancellationToken);

        var response = new CreateResourceResponse(
            resource.Id,
            resource.TenantId,
            resource.Name,
            resource.ResourceType,
            resource.Capacity,
            resource.BufferMinutesAfter);

        return Results.Created($"/admin/tenants/{tenantId}/resources/{resource.Id}", response);
    }

    internal static async Task<Resource> CreateAndPersistAsync(Guid tenantId, CreateResourceRequest request, IValidator<CreateResourceRequest> validator,
        AppDbContext dbContext, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        var resource = Resource.Create(
            tenantId,
            request.Name,
            request.ResourceType,
            request.Capacity,
            request.BufferMinutesAfter);

        dbContext.Resources.Add(resource);
        await dbContext.SaveChangesAsync(cancellationToken);
        loggerFactory.CreateLogger("BookingEngine.Api.Admin")
            .LogInformation("Created resource {ResourceId} for tenant {TenantId}", resource.Id, tenantId);
        return resource;
    }
}