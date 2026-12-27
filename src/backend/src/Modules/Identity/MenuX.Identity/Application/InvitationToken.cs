using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace MenuX.Identity.Application;

/// <summary>
/// The secret code of an invitation link (D8-8): 32 random bytes as base64url. Only its SHA-256 is stored; the code itself
/// exists in the email and in the invited person's browser, never in logs, messages or web server addresses.
/// </summary>
internal static class InvitationToken
{
    private const int Bytes = 32;
    private const int Characters = 43;

    public static (string Token, byte[] Hash) Create()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(Bytes));
        return (token, Hash(token));
    }

    /// <summary>The stored hash for a code from a link, or null if it can't be one.</summary>
    public static byte[]? TryHash(string? token) =>
        token is { Length: Characters } && Base64Url.IsValid(token) ? Hash(token) : null;

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));
}
