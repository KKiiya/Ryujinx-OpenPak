using Ryujinx.Common.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.OpenPak
{
    public sealed class OpenPakResponse
    {
        public int Status { get; init; }
        public byte[] BodyBytes { get; init; } = Array.Empty<byte>();
        public string Body => Encoding.UTF8.GetString(BodyBytes);
        public string ETag { get; init; } = string.Empty;
        public string ContentType { get; init; } = string.Empty;
        public string Location { get; init; } = string.Empty;
    }

    public static class OpenPakHttp
    {
        private static readonly object _certLock = new();
        private static readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);

        public static HttpClient CreatePublicClient(string site = null, TimeSpan? timeout = null)
        {
            HttpClient client = new() { Timeout = timeout ?? TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
            return client;
        }

        public static bool EnsureClientCertificate(string serverKey)
        {
            string certPath = OpenPakConfig.DevicePemPath(serverKey);
            string keyPath = OpenPakConfig.DeviceKeyPath(serverKey);
            lock (_certLock)
            {
                if (File.Exists(certPath) && File.Exists(keyPath))
                {
                    OpenPakConfig.RestrictFile(keyPath);
                    return true;
                }

                try
                {
                    using RSA rsa = RSA.Create(2048);
                    CertificateRequest request = new(
                        "CN=OpenPak Ryujinx device",
                        rsa,
                        HashAlgorithmName.SHA256,
                        RSASignaturePadding.Pkcs1);

                    using X509Certificate2 cert = request.CreateSelfSigned(
                        DateTimeOffset.UtcNow.AddDays(-1),
                        DateTimeOffset.UtcNow.AddDays(3650));

                    string pem = cert.ExportCertificatePem();
                    string keyPem = rsa.ExportPkcs8PrivateKeyPem();
                    OpenPakConfig.WriteAtomically(certPath, pem);
                    OpenPakConfig.WriteAtomically(keyPath, keyPem);
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Could not create the device certificate: {ex.Message}");
                    return false;
                }
            }
        }

        public static X509Certificate2 LoadClientCertificate(string serverKey)
        {
            if (!EnsureClientCertificate(serverKey))
            {
                return null;
            }

            try
            {
                string certPath = OpenPakConfig.DevicePemPath(serverKey);
                string keyPath = OpenPakConfig.DeviceKeyPath(serverKey);
                X509Certificate2 cert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
                if (OperatingSystem.IsWindows())
                {
                    // Schannel cannot use an ephemeral private key; import the PFX into the current user's key store.
                    byte[] pfx = cert.Export(X509ContentType.Pkcs12);
                    cert.Dispose();
                    return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
                }

                return cert;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Could not load the device certificate: {ex.Message}");
                return null;
            }
        }

        public static bool VerifyServerCertificate(string host, X509Certificate2 certificate, X509Chain chain, SslPolicyErrors errors)
        {
            if (certificate == null)
            {
                return false;
            }

            // A chain trusted by the host roots always passes.
            if (errors == SslPolicyErrors.None)
            {
                return true;
            }

            if (!HostMatchesCertificate(host, certificate))
            {
                Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] certificate host mismatch for {host} (errors={errors})");
                return false;
            }

            if (errors == SslPolicyErrors.RemoteCertificateNameMismatch)
            {
                // The host matched our own wildcard check above; the chain is trusted.
                return true;
            }

            if (!OpenPakNetwork.IsPinnedCaTrustedFor(host))
            {
                // Public hosts use the host trust store. Rebuild the chain explicitly in case
                // the platform callback reported an avoidable chain error.
                if (ValidateSystemCertificate(certificate, chain))
                {
                    return true;
                }

                Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] certificate rejected for {host} (errors={errors}, issuer={certificate.Issuer})");
                return false;
            }

            try
            {
                using X509Certificate2 ca = X509Certificate2.CreateFromPem(OpenPakNetwork.CaPem);
                X509Chain pinned = new();
                pinned.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                pinned.ChainPolicy.CustomTrustStore.Add(ca);
                pinned.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                pinned.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                if (chain != null)
                {
                    foreach (X509ChainElement element in chain.ChainElements)
                    {
                        pinned.ChainPolicy.ExtraStore.Add(element.Certificate);
                    }
                }

                bool ok = pinned.Build(certificate);
                if (ok || pinned.ChainStatus.All(status => status.Status is X509ChainStatusFlags.NoError))
                {
                    return true;
                }

                Logger.Warning?.Print(LogClass.ServiceSsl, $"[SSL] pinned certificate rejected for {host} (errors={errors})");
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool ValidateSystemCertificate(X509Certificate2 certificate, X509Chain chain)
        {
            try
            {
                using X509Chain built = new();
                built.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                built.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                if (chain != null)
                {
                    foreach (X509ChainElement element in chain.ChainElements)
                    {
                        built.ChainPolicy.ExtraStore.Add(element.Certificate);
                    }
                }

                bool ok = built.Build(certificate);
                return ok || built.ChainStatus.All(status => status.Status is X509ChainStatusFlags.NoError);
            }
            catch
            {
                return false;
            }
        }

        internal static bool HostMatchesCertificate(string host, X509Certificate2 certificate)
        {
            string name = OpenPakConfig.NormaliseHost(host);
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            if (IPAddress.TryParse(name, out IPAddress address))
            {
                foreach (string ip in CertificateSubjectAlternativeNames(certificate, dns: false))
                {
                    if (IPAddress.TryParse(ip, out IPAddress candidate) && candidate.Equals(address))
                    {
                        return true;
                    }
                }

                return false;
            }

            List<string> names = CertificateSubjectAlternativeNames(certificate, dns: true);
            if (names.Count == 0)
            {
                string commonName = certificate.GetNameInfo(X509NameType.SimpleName, false);
                if (!string.IsNullOrEmpty(commonName))
                {
                    names.Add(commonName);
                }
            }

            foreach (string pattern in names)
            {
                string candidate = OpenPakConfig.NormaliseHost(pattern);
                if (candidate == name)
                {
                    return true;
                }

                if (candidate.StartsWith("*.", StringComparison.Ordinal))
                {
                    int dot = name.IndexOf('.');
                    if (dot > 0 && name[(dot + 1)..] == candidate[2..])
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static List<string> CertificateSubjectAlternativeNames(X509Certificate2 certificate, bool dns)
        {
            List<string> result = [];
            foreach (X509Extension extension in certificate.Extensions)
            {
                if (extension.Oid?.Value != "2.5.29.17")
                {
                    continue;
                }

                try
                {
                    AsnReader reader = new(extension.RawData, AsnEncodingRules.DER);
                    AsnReader sequence = reader.ReadSequence();
                    while (sequence.HasData)
                    {
                        Asn1Tag tag = sequence.PeekTag();
                        if (tag.TagClass != TagClass.ContextSpecific)
                        {
                            sequence.ReadEncodedValue();
                            continue;
                        }

                        if (dns && tag.TagValue == 2)
                        {
                            result.Add(sequence.ReadCharacterString(UniversalTagNumber.IA5String, tag));
                        }
                        else if (!dns && tag.TagValue == 7)
                        {
                            byte[] bytes = sequence.ReadOctetString(tag);
                            result.Add(new IPAddress(bytes).ToString());
                        }
                        else
                        {
                            sequence.ReadEncodedValue();
                        }
                    }
                }
                catch
                {
                }
            }

            return result;
        }

        private static HttpClient CreateConsoleClient(string host, string serverHost, int port, string serverKey, TimeSpan? readTimeout = null)
        {
            IPAddress address = IPAddress.Parse(serverHost);
            X509Certificate2 clientCert = LoadClientCertificate(serverKey);

            SocketsHttpHandler handler = new()
            {
                ConnectTimeout = TimeSpan.FromSeconds(6),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    Socket socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
                SslOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
                        cert is X509Certificate2 cert2 && VerifyServerCertificate(host, cert2, chain, errors),
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                },
            };

            if (clientCert != null)
            {
                handler.SslOptions.ClientCertificates = [clientCert];
            }

            HttpClient client = new(handler) { Timeout = readTimeout ?? TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
            return client;
        }

        private static HttpClient GetConsoleClient(string host, string serverHost, int port, string serverKey)
        {
            string key = $"console|{host}|{serverHost}|{port}|{serverKey}";
            return _clients.GetOrAdd(key, _ => CreateConsoleClient(host, serverHost, port, serverKey));
        }

        private static HttpClient GetPublicClient(string site, TimeSpan timeout)
        {
            string key = $"public|{site}|{(int)timeout.TotalMilliseconds}";
            return _clients.GetOrAdd(key, _ => CreatePublicClient(site, timeout));
        }

        private static string ConsoleHost => OpenPakSession.ServerHost;
        private static int ConsolePort => OpenPakSession.ServerPort;
        private static string ConsoleServerKey => OpenPakSession.ServerKey;

        public static OpenPakResponse Send(string method, string host, string pathAndQuery, string contentType = "", byte[] body = null, IEnumerable<KeyValuePair<string, string>> headers = null, bool console = true)
        {
            if (console && !OpenPakSession.Enabled)
            {
                return new OpenPakResponse();
            }

            string targetHost = OpenPakConfig.NormaliseHost(host);
            byte[] payload = body ?? Array.Empty<byte>();

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    HttpClient client = console
                        ? GetConsoleClient(targetHost, ConsoleHost, ConsolePort, ConsoleServerKey)
                        : GetPublicClient("https://" + targetHost, TimeSpan.FromSeconds(15));

                    using HttpRequestMessage request = new(new HttpMethod(method), $"https://{targetHost}{pathAndQuery}");
                    if (headers != null)
                    {
                        foreach (KeyValuePair<string, string> header in headers)
                        {
                            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }

                    if (!string.IsNullOrEmpty(contentType))
                    {
                        request.Content = new ByteArrayContent(payload);
                        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                    }

                    if (console && targetHost == OpenPakSession.DauthHost)
                    {
                        request.Headers.TryAddWithoutValidation("X-OpenPak-Console-Session", OpenPakSession.ConsoleSession);
                    }

                    using HttpResponseMessage response = client.Send(request, HttpCompletionOption.ResponseContentRead);
                    byte[] responseBytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    string etag = response.Headers.ETag?.Tag ?? string.Empty;
                    if (string.IsNullOrEmpty(etag) && response.Headers.TryGetValues("ETag", out IEnumerable<string> etags))
                    {
                        etag = etags.FirstOrDefault() ?? string.Empty;
                    }

                    return new OpenPakResponse
                    {
                        Status = (int)response.StatusCode,
                        BodyBytes = responseBytes,
                        ETag = etag,
                        ContentType = response.Content.Headers.ContentType?.ToString() ?? string.Empty,
                        Location = response.Headers.Location?.ToString() ?? string.Empty,
                    };
                }
                catch (Exception ex) when (attempt < 2 && ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    Thread.Sleep(200);
                }
                catch (Exception ex)
                {
                    Exception root = ex.GetBaseException();
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] {method} {targetHost} failed: {ex.GetType().Name}: {ex.Message} ({root.GetType().Name}: {root.Message})");
                    return new OpenPakResponse();
                }
            }

            return new OpenPakResponse();
        }

        public static OpenPakResponse SendPublic(string method, Uri site, string pathAndQuery, string contentType = "", byte[] body = null, IEnumerable<KeyValuePair<string, string>> headers = null, TimeSpan? timeout = null)
        {
            try
            {
                TimeSpan clientTimeout = timeout ?? TimeSpan.FromSeconds(15);
                HttpClient client = GetPublicClient(site.GetLeftPart(UriPartial.Authority), clientTimeout);
                using HttpRequestMessage request = new(new HttpMethod(method), site.GetLeftPart(UriPartial.Authority) + pathAndQuery);
                if (headers != null)
                {
                    foreach (KeyValuePair<string, string> header in headers)
                    {
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                if (!string.IsNullOrEmpty(contentType))
                {
                    request.Content = new ByteArrayContent(body ?? Array.Empty<byte>());
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }

                using HttpResponseMessage response = client.Send(request, HttpCompletionOption.ResponseContentRead);
                string etag = response.Headers.ETag?.Tag ?? string.Empty;
                if (string.IsNullOrEmpty(etag) && response.Headers.TryGetValues("ETag", out IEnumerable<string> etags))
                {
                    etag = etags.FirstOrDefault() ?? string.Empty;
                }

                return new OpenPakResponse
                {
                    Status = (int)response.StatusCode,
                    BodyBytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(),
                    ETag = etag,
                    ContentType = response.Content.Headers.ContentType?.ToString() ?? string.Empty,
                    Location = response.Headers.Location?.ToString() ?? string.Empty,
                };
            }
            catch (Exception ex)
            {
                Exception root = ex.GetBaseException();
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] {method} {site.GetLeftPart(UriPartial.Authority)}{pathAndQuery} failed: {ex.GetType().Name}: {ex.Message} ({root.GetType().Name}: {root.Message})");
                return new OpenPakResponse();
            }
        }

        public static OpenPakResponse Get(string host, string pathAndQuery, IEnumerable<KeyValuePair<string, string>> headers = null, bool console = true)
            => Send("GET", host, pathAndQuery, string.Empty, null, headers, console);

        public static OpenPakResponse Post(string host, string pathAndQuery, string body, string contentType, string bearer = "", bool console = true)
        {
            List<KeyValuePair<string, string>> headers = [];
            if (!string.IsNullOrEmpty(bearer))
            {
                headers.Add(new("Authorization", "Bearer " + bearer));
            }

            return Send("POST", host, pathAndQuery, contentType, Encoding.UTF8.GetBytes(body ?? string.Empty), headers, console);
        }

        public static OpenPakResponse Patch(string host, string pathAndQuery, string body, string contentType, string bearer = "", bool console = true)
        {
            List<KeyValuePair<string, string>> headers = [];
            if (!string.IsNullOrEmpty(bearer))
            {
                headers.Add(new("Authorization", "Bearer " + bearer));
            }

            return Send("PATCH", host, pathAndQuery, contentType, Encoding.UTF8.GetBytes(body ?? string.Empty), headers, console);
        }

        public static OpenPakResponse Delete(string host, string pathAndQuery, string bearer = "", bool console = true)
        {
            List<KeyValuePair<string, string>> headers = [];
            if (!string.IsNullOrEmpty(bearer))
            {
                headers.Add(new("Authorization", "Bearer " + bearer));
            }

            return Send("DELETE", host, pathAndQuery, string.Empty, null, headers, console);
        }
    }
}
