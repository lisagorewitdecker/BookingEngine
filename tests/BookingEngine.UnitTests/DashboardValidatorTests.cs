using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Persistence;
using BookingEngine.Api.Common.Tenancy;
using BookingEngine.Api.Features.Admin.Resources;
using BookingEngine.Api.Features.Dashboard;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.UnitTests;

public sealed class DashboardValidatorTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CancelBookingValidator_RejectsMissingReason(string reason)
    {
        var result = new CancelBookingValidator().Validate(new CancelBookingRequest(reason));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(CancelBookingRequest.Reason));
    }

    [Theory]
    [InlineData("", ResourceType.Room, 1, 0)]
    [InlineData("Updated room", ResourceType.Room, 0, 0)]
    [InlineData("Updated room", ResourceType.Room, 1, -1)]
    public void UpdateResourceValidator_RejectsInvalidResourceFields(
        string name,
        ResourceType resourceType,
        int capacity,
        int bufferMinutesAfter)
    {
        var request = new UpdateResourceRequest(name, resourceType, capacity, bufferMinutesAfter, true);

        var result = new UpdateResourceValidator().Validate(request);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void BookingExactSlotIndex_IsNotUnique()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=bookingengine_test")
            .Options;
        using var dbContext = new AppDbContext(options, new TenantContext());

        var exactSlotIndex = dbContext.Model.FindEntityType(typeof(Booking))!.GetIndexes()
            .Single(index => index.Properties.Select(property => property.Name)
                .SequenceEqual(["TenantId", "ResourceId", "StartUtc", "EndUtc"]));

        Assert.False(exactSlotIndex.IsUnique);
    }
}