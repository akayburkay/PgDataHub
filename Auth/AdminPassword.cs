using Microsoft.AspNetCore.Identity;

namespace PgDataHub.Auth;

internal static class AdminPassword
{
    private static readonly PasswordHasher<string> Hasher = new();

    public static string Hash(string password)
    {
        if (password.Length < 12 || password.Contains('\r') || password.Contains('\n'))
            throw new ArgumentException("Administrator password must be at least 12 characters on one line.");
        return Hasher.HashPassword("administrator", password);
    }

    public static bool Verify(string? hash, string password)
    {
        if (string.IsNullOrEmpty(hash)) return false;
        try { return Hasher.VerifyHashedPassword("administrator", hash, password) != PasswordVerificationResult.Failed; }
        catch (FormatException) { return false; }
    }
}
