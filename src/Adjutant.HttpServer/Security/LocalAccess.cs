using System.Security.Cryptography;
using System.Text;

namespace Adjutant.HttpServer.Security;

/// <summary>Single local OAuth owner. Only use 32 random bytes encoded as lowercase hex. Never an API key.</summary>
public sealed class LocalAccess
{
    internal const string PrivateClaim = "adjutant:private-console";
    internal const string Scheme = "local";
    private readonly byte[] _digest;
    internal string Subject { get; }

    internal LocalAccess(string digest)
    {
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Expected SHA256 of a random 256-bit access code.");
        _digest = Convert.FromHexString(digest);
        Subject = Convert.ToHexString(SHA256.HashData(_digest));
    }

    internal bool Verify(string? code) =>
        code is { Length: 64 } && code.All(char.IsAsciiHexDigitLower) &&
        CryptographicOperations.FixedTimeEquals(_digest, SHA256.HashData(Encoding.ASCII.GetBytes(code)));
}
