using System.Security.Cryptography;
using System.Text;

namespace BookingEngine.Api.Common.Authentication;

public static class SharedSecret
{
    public static bool Matches(string? configured, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(supplied))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(configured),
            Encoding.UTF8.GetBytes(supplied));
    }
}