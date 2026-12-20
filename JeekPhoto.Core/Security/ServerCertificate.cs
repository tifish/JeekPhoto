using System.Security.Cryptography.X509Certificates;
using JeekTools.Sync;

namespace JeekPhoto.Core.Security;

/// <summary>
/// Self-signed HTTPS certificate backed by <see cref="SelfSignedTlsCertificate"/> (ECDSA P-256,
/// anonymous CN, 50-year validity, DPAPI-encrypted at rest on Windows with seamless in-place
/// migration of legacy plaintext PFX files).
/// </summary>
public static class ServerCertificate
{
    public static X509Certificate2 LoadOrCreate(string path) =>
        SelfSignedTlsCertificate.LoadOrCreate(path);

    /// <summary>Uppercase hex SHA-256 of the DER certificate, as pinned by clients.</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        SelfSignedTlsCertificate.GetSha256FingerprintUpper(certificate);
}
