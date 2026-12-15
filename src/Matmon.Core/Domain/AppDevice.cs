using System.Security.Cryptography;
using System.Text;

namespace Matmon.Core.Domain;

/// <summary>
/// A native app (the Matmon iPhone app) signed in to a user's account by device sign-in: the app showed a code, the user
/// allowed it on <c>/account/apps/link</c>, and the app got a token (<c>mma_...</c>) for <c>/api/app/v1</c>. It acts as that
/// user with that user's role. Only a SHA-256 hash of the token is kept. Belongs to the user and to THIS instance: never in
/// a backup, and a user who is deleted takes their apps along. Listed on Account > Security ("Apps") with "Disconnect".
/// </summary>
public sealed class AppDevice
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    /// <summary>What the user sees: the name the app gave ("iPhone von Matthias").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Which app it is ("matmon-ios").</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>SHA-256 of the token, lower-case hex.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedUtc { get; set; }

    /// <summary>When the app last called the API (written at most every 10 minutes).</summary>
    public DateTimeOffset? LastUsedUtc { get; set; }

    public AppDevice Clone() => (AppDevice)MemberwiseClone();
}

/// <summary>Making and checking the token of an <see cref="AppDevice"/>.</summary>
public static class AppDeviceSecret
{
    /// <summary>Every app token starts with this, so a leaked one is recognised (and never mistaken for an API token, <c>mmt_</c>).</summary>
    public const string Marker = "mma_";

    /// <summary><c>mma_</c> + 32 random bytes, base64url (43 characters).</summary>
    public static string Generate() => Marker + Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret.Trim()))).ToLowerInvariant();

    /// <summary>Whether the stored hash belongs to this secret, compared in constant time.</summary>
    public static bool Matches(string storedHash, string secret) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(secret)), Encoding.ASCII.GetBytes(storedHash));

    /// <summary>The token from <c>Authorization: Bearer ...</c>, or null.</summary>
    public static string? FromAuthorization(string? authorization)
    {
        if (authorization is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var value = auth["Bearer ".Length..].Trim();
            return value.Length == 0 ? null : value;
        }
        return null;
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
