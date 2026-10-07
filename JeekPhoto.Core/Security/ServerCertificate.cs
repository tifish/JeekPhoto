using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace JeekPhoto.Core.Security;

/// <summary>
/// Self-signed HTTPS certificate. Phones pin its SHA-256 fingerprint, delivered through the
/// pairing QR code, so no CA or domain validation is involved and the certificate never has
/// to be renewed.
/// </summary>
public static class ServerCertificate
{
    public static X509Certificate2 LoadOrCreate(string path)
    {
        if (File.Exists(path))
            return X509CertificateLoader.LoadPkcs12FromFile(path, password: null);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=JeekPhoto", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        request.CertificateExtensions.Add(san.Build());

        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(50));
        var pfx = created.Export(X509ContentType.Pfx);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, pfx);
        // Reload from the PFX: SChannel cannot serve TLS with the in-memory ephemeral key.
        return X509CertificateLoader.LoadPkcs12(pfx, password: null);
    }

    /// <summary>Uppercase hex SHA-256 of the DER certificate, as pinned by the phone.</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData));
}
