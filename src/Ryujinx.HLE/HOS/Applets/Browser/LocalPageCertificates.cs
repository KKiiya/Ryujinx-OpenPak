using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ryujinx.HLE.HOS.Applets.Browser
{
    /// <summary>
    /// The certificates of the pages served by the emulator. The browser of the console encrypts its
    /// connections itself, so a page keeps its https address only with a certificate it trusts: they are
    /// signed by an authority made in memory for this run, known to nothing but the emulated console.
    /// The real certificate of the host is checked by the emulator when it gets the page.
    /// </summary>
    internal static class LocalPageCertificates
    {
        private const int KeySize = 2048;

        private static readonly Lazy<X509Certificate2> _authority = new(CreateAuthority);
        private static readonly ConcurrentDictionary<string, Lazy<X509Certificate2>> _pages = new();

        /// <summary>
        /// The authority the browser has to trust, null if no page needed one yet.
        /// </summary>
        public static byte[] Authority => _authority.IsValueCreated ? _authority.Value.RawData : null;

        public static X509Certificate2 Get(string host)
            => _pages.GetOrAdd(host, name => new Lazy<X509Certificate2>(() => CreatePage(name))).Value;

        private static X509Certificate2 CreateAuthority()
        {
            using RSA key = RSA.Create(KeySize);
            CertificateRequest request = new("CN=OpenPak Ryujinx, O=OpenPak", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(10));
        }

        private static X509Certificate2 CreatePage(string host)
        {
            X509Certificate2 authority = _authority.Value;

            using RSA key = RSA.Create(KeySize);
            CertificateRequest request = new($"CN={host}, O=OpenPak", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            SubjectAlternativeNameBuilder names = new();

            names.AddDnsName(host);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));

            using X509Certificate2 signed = request.Create(authority, authority.NotBefore, authority.NotAfter, RandomNumberGenerator.GetBytes(16));
            using X509Certificate2 withKey = signed.CopyWithPrivateKey(key);

            // Windows can't use a key that is only in memory for the server side of a connection.
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet);
        }
    }
}
