using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Features.Admin;
using BookingEngine.Api.Features.Admin.Availability;
using BookingEngine.Api.Features.Admin.Resources;
using BookingEngine.Api.Features.Admin.Tenants;

namespace BookingEngine.UnitTests;

public sealed class AdminValidatorTests
{
    [Fact]
    public void AdminApiOptions_AllowsUnsetKeyAndRejectsConfiguredKeyUnder32Bytes()
    {
        Assert.True(AdminApiOptions.HasValidApiKeyLength(null));
        Assert.False(AdminApiOptions.HasValidApiKeyLength("short-key"));
        Assert.False(AdminApiOptions.HasValidApiKeyLength(new string(' ', 32)));
        Assert.True(AdminApiOptions.HasValidApiKeyLength("12345678901234567890123456789012"));
        Assert.True(AdminApiOptions.HasValidApiKeyLength("éééééééééééééééé"));
    }

    [Theory]
    [InlineData("bad slug")]
    [InlineData("Uppercase")]
    [InlineData("-leading-hyphen")]
    public void CreateTenantValidator_RejectsInvalidSlugs(string slug)
    {
        var result = new CreateTenantValidator().Validate(new CreateTenantRequest("Tenant", slug, "UTC"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(CreateTenantRequest.Slug));
    }

    [Fact]
    public void CreateTenantValidator_RejectsUnknownTimezone()
    {
        var result = new CreateTenantValidator().Validate(new CreateTenantRequest("Tenant", "tenant", "Not/A-Timezone"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(CreateTenantRequest.IanaTimezone));
    }

    [Fact]
    public void CreateTenantValidator_RejectsWindowsTimezoneIdentifiers()
    {
        var result = new CreateTenantValidator().Validate(new CreateTenantRequest("Tenant", "tenant", "Pacific Standard Time"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(CreateTenantRequest.IanaTimezone));
    }

    [Fact]
    public void CreateResourceValidator_RejectsInvalidCapacityAndBuffer()
    {
        var result = new CreateResourceValidator().Validate(
            new CreateResourceRequest("Room", ResourceType.Room, Capacity: 0, BufferMinutesAfter: -1));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(CreateResourceRequest.Capacity));
        Assert.Contains(result.Errors, error => error.PropertyName == nameof(CreateResourceRequest.BufferMinutesAfter));
    }

    [Fact]
    public void ReplaceAvailabilityValidator_RejectsOverlapAndEndBeforeStart()
    {
        var request = new ReplaceAvailabilityRequest(
        [
            new AvailabilityWindowRequest(DayOfWeek.Monday, new TimeOnly(9, 0), new TimeOnly(11, 0)),
            new AvailabilityWindowRequest(DayOfWeek.Monday, new TimeOnly(10, 30), new TimeOnly(12, 0)),
            new AvailabilityWindowRequest(DayOfWeek.Tuesday, new TimeOnly(13, 0), new TimeOnly(12, 0))
        ]);

        var result = new ReplaceAvailabilityValidator().Validate(request);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.ErrorMessage.Contains("overlap", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, error => error.PropertyName.Contains("EndLocalTime", StringComparison.Ordinal));
    }
}