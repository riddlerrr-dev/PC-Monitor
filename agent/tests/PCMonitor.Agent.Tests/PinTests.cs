using System.Security.Cryptography;

namespace PCMonitor.Agent.Tests;

public class PinTests
{
    [Fact]
    public void PinIsTheSha256OfTheSubjectPublicKeyInfo()
    {
        using var cert = TestFiles.Certificate();
        var expected = Convert.ToHexStringLower(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));
        Assert.Equal(expected, Pin.Of(cert));
        Assert.True(Pin.IsValid(Pin.Of(cert)));
    }

    [Fact]
    public void SameKeyMatchesEvenWithANewCertificate()
    {
        // The hub renews its certificate from the same key; the pin must still match.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=a", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var renewed = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=b", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-20), DateTimeOffset.UtcNow.AddYears(-19)); // long expired
        using (first)
        using (renewed)
        {
            Assert.True(Pin.Matches(Pin.Of(renewed), Pin.Of(first)));
        }
    }

    [Fact]
    public void AnotherKeyDoesNotMatch()
    {
        using var hub = TestFiles.Certificate();
        using var other = TestFiles.Certificate();
        Assert.False(Pin.Matches(Pin.Of(other), Pin.Of(hub)));
    }

    [Fact]
    public void NoCertificateOrNoPinNeverMatches()
    {
        using var hub = TestFiles.Certificate();
        Assert.Null(Pin.Of(null));
        Assert.False(Pin.Matches(null, Pin.Of(hub)));
        Assert.False(Pin.Matches(Pin.Of(hub), null));
        Assert.False(Pin.Matches("", ""));
        Assert.False(Pin.Matches("abc", "abc")); // not a pin at all
    }

    [Fact]
    public void CaseDoesNotMatter()
    {
        using var hub = TestFiles.Certificate();
        var pin = Pin.Of(hub)!;
        Assert.True(Pin.Matches(pin.ToUpperInvariant(), pin));
    }

    [Fact]
    public void DisplayIsLikeSettings()
    {
        var pin = new string('a', 60) + "0f9e";
        var display = Pin.Display(pin);
        Assert.StartsWith("AAAA AAAA", display, StringComparison.Ordinal);
        Assert.EndsWith("AAAA 0F9E", display, StringComparison.Ordinal);
        Assert.Equal(16, display.Split(' ').Length);
    }
}
