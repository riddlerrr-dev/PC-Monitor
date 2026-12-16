using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PCMonitor.Agent;

/// <summary>
/// The hub's pin (docs/decisions/0002-agent-api.md): the SHA-256 of its certificate's SubjectPublicKeyInfo, as lowercase
/// hex, the same as the hub's <c>spki_sha256</c>. Pinning the key rather than the certificate lets the hub renew its
/// certificate without pairing again. The certificate's dates, name and issuer are never looked at.
/// </summary>
internal static class Pin
{
    public const int HexLength = 64;

    /// <summary>The pin of the certificate a server presented, or null if there was none.</summary>
    public static string? Of(X509Certificate? certificate)
    {
        if (certificate is null)
        {
            return null;
        }

        if (certificate is X509Certificate2 cert2)
        {
            return OfKey(cert2);
        }

        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return OfKey(copy);
    }

    private static string OfKey(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>Whether <paramref name="seen"/> is the pinned key, compared in constant time.</summary>
    public static bool Matches(string? seen, string? pinned) =>
        seen is not null && pinned is not null && IsValid(pinned) && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(seen.ToLowerInvariant()), Encoding.ASCII.GetBytes(pinned.ToLowerInvariant()));

    public static bool IsValid(string? pin) => pin is { Length: HexLength } && pin.All(Uri.IsHexDigit);

    /// <summary>The pin for people, as Settings shows it: uppercase hex in groups of four.</summary>
    public static string Display(string pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var upper = pin.ToUpperInvariant();
        return string.Join(' ', Enumerable.Range(0, (upper.Length + 3) / 4)
            .Select(i => upper.Substring(i * 4, Math.Min(4, upper.Length - (i * 4)))));
    }
}
