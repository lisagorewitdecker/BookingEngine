using BookingEngine.Api.Common.Domain;

namespace BookingEngine.UnitTests;

public sealed class BookingDomainEventTests
{
    [Fact]
    public void BookingTransitions_RaiseTenantScopedEvents()
    {
        var tenantId = Guid.NewGuid();
        var resource = Resource.Create(tenantId, "Test resource", ResourceType.Room);
        var now = DateTime.UtcNow;
        var start = now.AddDays(1);
        var end = start.AddHours(1);
        var booking = Booking.Create(
            tenantId, resource, "customer@example.com", "test-key", start, end, now, autoConfirm: false);

        var created = Assert.IsType<BookingCreatedEvent>(Assert.Single(booking.DomainEvents));
        Assert.NotEqual(Guid.Empty, created.EventId);
        Assert.Equal(now, created.OccurredAtUtc);
        Assert.Equal(booking.Id, created.BookingId);
        Assert.Equal(tenantId, created.TenantId);
        Assert.Equal(resource.Id, created.ResourceId);
        Assert.Equal("customer@example.com", created.CustomerEmail);
        Assert.Equal(start, created.StartUtc);
        Assert.Equal(end, created.EndUtc);

        booking.ClearDomainEvents();
        booking.Confirm(now);
        var confirmed = Assert.IsType<BookingConfirmedEvent>(Assert.Single(booking.DomainEvents));
        Assert.NotEqual(Guid.Empty, confirmed.EventId);
        Assert.Equal(now, confirmed.OccurredAtUtc);
        Assert.Equal(booking.Id, confirmed.BookingId);
        Assert.Equal(tenantId, confirmed.TenantId);
        Assert.Equal(resource.Id, confirmed.ResourceId);

        booking.ClearDomainEvents();
        var cancelledByUserId = Guid.NewGuid();
        Assert.True(booking.Cancel("Changed plans", cancelledByUserId, now));
        var cancelled = Assert.IsType<BookingCancelledEvent>(Assert.Single(booking.DomainEvents));
        Assert.NotEqual(Guid.Empty, cancelled.EventId);
        Assert.Equal(now, cancelled.OccurredAtUtc);
        Assert.Equal(booking.Id, cancelled.BookingId);
        Assert.Equal(tenantId, cancelled.TenantId);
        Assert.Equal(resource.Id, cancelled.ResourceId);
        Assert.Equal(start, cancelled.StartUtc);
        Assert.Equal(end, cancelled.EndUtc);
        Assert.Equal("Changed plans", cancelled.Reason);
        Assert.Equal(cancelledByUserId, cancelled.CancelledByUserId);
        Assert.Equal(now, booking.CancelledAtUtc);
        Assert.Equal(cancelledByUserId, booking.CancelledByUserId);

        booking.ClearDomainEvents();
        Assert.False(booking.Cancel("A later reason", Guid.NewGuid(), now.AddMinutes(1)));
        Assert.Empty(booking.DomainEvents);
        Assert.Equal("Changed plans", booking.CancellationReason);
        Assert.Equal(now, booking.CancelledAtUtc);
        Assert.Equal(cancelledByUserId, booking.CancelledByUserId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancel_RejectsBookingsAtTheirStartTime(bool autoConfirm)
    {
        var tenantId = Guid.NewGuid();
        var resource = Resource.Create(tenantId, "Test resource", ResourceType.Room);
        var now = DateTime.UtcNow;
        var start = now.AddHours(1);
        var booking = Booking.Create(
            tenantId, resource, "customer@example.com", Guid.NewGuid().ToString(), start, start.AddHours(1), now,
            autoConfirm);

        var exception = Assert.Throws<DomainException>(() =>
            booking.Cancel("Changed plans", Guid.NewGuid(), start));

        Assert.Equal("booking.cancellation_window_closed", exception.Code);
    }

    [Fact]
    public void Cancel_AllowsBookingStartingWithinTwoHours()
    {
        var tenantId = Guid.NewGuid();
        var resource = Resource.Create(tenantId, "Test resource", ResourceType.Room);
        var now = DateTime.UtcNow;
        var start = now.AddHours(1);
        var booking = Booking.Create(
            tenantId, resource, "customer@example.com", Guid.NewGuid().ToString(), start, start.AddHours(1), now);

        Assert.True(booking.Cancel("Changed plans", Guid.NewGuid(), now));
    }
}