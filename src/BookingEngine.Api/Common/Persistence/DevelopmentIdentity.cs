namespace BookingEngine.Api.Common.Persistence;

public static class DevelopmentIdentity
{
    public const string UserIdString = "f5dd9e7e-7dc7-4e8c-89e2-0fcbe401fe64";

    public static readonly Guid UserId = Guid.Parse(UserIdString);
}