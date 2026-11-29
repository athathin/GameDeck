using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GameDeck.Services;

/// <summary>
/// Remote's own certificate, for the encrypted connection with the GameDeck app. Made once on this PC and kept in the user's
/// Windows certificate store (Current User › Personal), so its private key is protected by the Windows account like any other.
/// It isn't trusted by anyone on its own: the app learns its fingerprint from the QR code it scans when pairing, and from then on
/// talks only to this certificate ("pinning"), so nobody in the middle can pretend to be the PC.
/// </summary>
internal static class RemoteCertificate
{
    private static readonly string Subject = $"CN={AppInfo.DisplayName} Remote";
    private static X509Certificate2? _cert;
    private static readonly object Gate = new();

    /// <summary>The certificate (made the first time it is asked for).</summary>
    public static X509Certificate2 Get()
    {
        lock (Gate)
            return _cert ??= Find() ?? Create();
    }

    /// <summary>The certificate's SHA-256 fingerprint, base64url (as the QR code carries it, and as the app compares it).</summary>
    public static string Fingerprint() => Fingerprint(Get().RawData);

    internal static string Fingerprint(byte[] rawCertificate) => RemoteProtocol.Base64Url(SHA256.HashData(rawCertificate));

    private static X509Certificate2? Find()
    {
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);

            return store.Certificates
                .Find(X509FindType.FindBySubjectDistinguishedName, Subject, validOnly: false)
                .Where(c => c.HasPrivateKey && c.NotAfter > DateTime.Now.AddDays(30))
                .OrderByDescending(c => c.NotAfter)
                .FirstOrDefault();
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static X509Certificate2 Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));   // server

        using var made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(20));

        // Windows' TLS needs a key that is saved, not one that only lives in memory: through a PFX into the user's store
        var cert = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null,
                                                    X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.UserKeySet);
        cert.FriendlyName = $"{AppInfo.DisplayName} Remote (encrypted connection with the phone app)";

        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(cert);
        }
        catch (CryptographicException)
        {
            // not saved: works until GameDeck closes; paired apps would need to pair again after that
        }

        return cert;
    }
}
