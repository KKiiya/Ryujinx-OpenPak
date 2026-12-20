using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Ryujinx.OpenPak
{
    public sealed class OpenPakIpRedirect
    {
        public byte[] FromIp { get; init; }
        public int FromPort { get; init; }
        public byte[] ToIp { get; init; }
        public int ToPort { get; init; }
        public bool Tcp { get; init; }
    }

    public sealed class OpenPakCeilingData
    {
        public long Version { get; init; }
        public string Issued { get; init; } = string.Empty;
        public Dictionary<string, List<string>> Platforms { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<OpenPakIpRedirect>> IpRedirects { get; init; } = new(StringComparer.Ordinal);

        public IReadOnlyList<string> FamiliesFor(string platform)
            => Platforms.TryGetValue(platform, out List<string> list) ? list : Array.Empty<string>();

        public IReadOnlyList<OpenPakIpRedirect> IpRedirectsFor(string platform)
            => IpRedirects.TryGetValue(platform, out List<OpenPakIpRedirect> list) ? list : Array.Empty<OpenPakIpRedirect>();
    }

    public enum OpenPakCeilingSource
    {
        Fetched,
        Cached,
        BuiltIn,
    }

    public sealed class OpenPakCeilingResult
    {
        public OpenPakCeilingSource Source { get; init; } = OpenPakCeilingSource.BuiltIn;
        public OpenPakCeilingData Ceiling { get; init; } = new();
        public string Error { get; init; } = string.Empty;
    }

    public static class OpenPakCeiling
    {
        private const string CeilingOrigin = "https://openpak.org";
        private const string CeilingPath = "/api/v1/network/ceiling";

        private static readonly object _mutex = new();
        private static OpenPakCeilingData _current;

        // Pinned Ed25519 public key: keyid 36e8bcdd93c2c1a1d7e5d87bbba05a7a4f97882131cf6878f1c053a25a377fe4.
        private static readonly byte[] PinnedKey =
        [
            0x0f, 0xd2, 0xa2, 0x66, 0x08, 0x68, 0xe5, 0x3d, 0x20, 0xfc, 0x81, 0x1e, 0x3f, 0x15, 0x71, 0x0c,
            0xb1, 0xad, 0x15, 0x7b, 0xa7, 0xda, 0x80, 0x19, 0xf7, 0xa5, 0x9e, 0x8a, 0xd6, 0x04, 0xd8, 0x7c,
        ];

        private static readonly string PinnedKeyId = Convert.ToHexString(SHA256.HashData(PinnedKey)).ToLowerInvariant();

        public static OpenPakCeilingData CompiledCeiling()
        {
            string[] families =
            [
                ".nintendo.net", ".nintendo.com", ".nintendo.co.jp", ".nintendowifi.net",
                ".nintendo-europe.com", ".gamespy.com", ".openpak.org", ".among.us",
                ".photonengine.io",
            ];

            Dictionary<string, List<string>> platforms = new(StringComparer.Ordinal);
            foreach (string platform in new[] { "switch", "wiiu", "3ds", "wii", "ds" })
            {
                platforms[platform] = families.ToList();
            }

            return new OpenPakCeilingData { Version = 0, Platforms = platforms };
        }

        public static bool FamilyWellFormed(string family)
        {
            if (string.IsNullOrEmpty(family) || family.Length < 2 || family[0] != '.')
            {
                return false;
            }

            int labels = 0;
            int start = 1;
            while (true)
            {
                int dot = family.IndexOf('.', start);
                string label = dot < 0 ? family[start..] : family[start..dot];
                if (label.Length == 0 || label.Length > 63 || label[0] == '-' || label[^1] == '-')
                {
                    return false;
                }

                foreach (char c in label)
                {
                    if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-'))
                    {
                        return false;
                    }
                }

                labels++;
                if (dot < 0)
                {
                    break;
                }

                start = dot + 1;
            }

            return labels >= 2;
        }

        private static bool TryDecodeBase64(string text, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(text) || text.Length % 4 != 0)
            {
                return false;
            }

            try
            {
                bytes = Convert.FromBase64String(text);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool VerifyEd25519(byte[] message, byte[] signature, byte[] publicKey)
        {
            try
            {
                return Ed25519.Verify(signature, message, publicKey);
            }
            catch
            {
                return false;
            }
        }

        public static OpenPakCeilingData Verify(string envelopeJson, out string error)
        {
            error = string.Empty;
            string payloadText;
            byte[] payloadBytes;
            try
            {
                using JsonDocument envelope = JsonDocument.Parse(envelopeJson);
                if (envelope.RootElement.ValueKind != JsonValueKind.Object ||
                    !envelope.RootElement.TryGetProperty("payload", out JsonElement payloadElement) ||
                    payloadElement.ValueKind != JsonValueKind.String)
                {
                    error = "envelope has no payload";
                    return null;
                }

                if (!TryDecodeBase64(payloadElement.GetString(), out payloadBytes))
                {
                    error = "payload is not base64";
                    return null;
                }

                payloadText = Encoding.UTF8.GetString(payloadBytes);
                if (!envelope.RootElement.TryGetProperty("signatures", out JsonElement signatures) ||
                    signatures.ValueKind != JsonValueKind.Array || signatures.GetArrayLength() == 0)
                {
                    error = "envelope has no signatures";
                    return null;
                }

                bool verified = false;
                bool knownKey = false;
                foreach (JsonElement signature in signatures.EnumerateArray())
                {
                    if (signature.ValueKind != JsonValueKind.Object ||
                        !signature.TryGetProperty("keyid", out JsonElement keyId) || keyId.ValueKind != JsonValueKind.String ||
                        !signature.TryGetProperty("sig", out JsonElement sig) || sig.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string keyIdText = (keyId.GetString() ?? string.Empty).ToLowerInvariant();
                    if (keyIdText != PinnedKeyId || !TryDecodeBase64(sig.GetString(), out byte[] sigBytes))
                    {
                        continue;
                    }

                    knownKey = true;
                    if (sigBytes.Length == 64 && VerifyEd25519(payloadBytes, sigBytes, PinnedKey))
                    {
                        verified = true;
                    }
                }

                if (!verified)
                {
                    error = knownKey ? "bad signature" : "no signature under a pinned keyid";
                    return null;
                }
            }
            catch (Exception ex)
            {
                error = $"envelope does not parse: {ex.Message}";
                return null;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(payloadText);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out JsonElement type) || type.GetString() != "openpak-ceiling")
                {
                    error = "payload type is not openpak-ceiling";
                    return null;
                }

                if (!root.TryGetProperty("version", out JsonElement versionElement) ||
                    versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt64(out long version) || version <= 0)
                {
                    error = "payload version is not a positive integer";
                    return null;
                }

                if (!root.TryGetProperty("platforms", out JsonElement platformsElement) ||
                    platformsElement.ValueKind != JsonValueKind.Object)
                {
                    error = "payload has no platforms";
                    return null;
                }

                Dictionary<string, List<string>> platforms = new(StringComparer.Ordinal);
                foreach (JsonProperty platform in platformsElement.EnumerateObject())
                {
                    if (platform.Value.ValueKind != JsonValueKind.Array)
                    {
                        error = $"platform {platform.Name} is not a list";
                        return null;
                    }

                    List<string> families = [];
                    foreach (JsonElement entry in platform.Value.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String || !FamilyWellFormed(entry.GetString()))
                        {
                            error = $"platform {platform.Name} has a malformed family {entry}";
                            return null;
                        }

                        families.Add(entry.GetString());
                    }

                    platforms[platform.Name] = families;
                }

                Dictionary<string, List<OpenPakIpRedirect>> ipRedirects = new(StringComparer.Ordinal);
                if (root.TryGetProperty("ip_redirects", out JsonElement redirects))
                {
                    if (redirects.ValueKind != JsonValueKind.Object)
                    {
                        error = "ip_redirects is not an object";
                        return null;
                    }

                    foreach (JsonProperty platform in redirects.EnumerateObject())
                    {
                        if (platform.Value.ValueKind != JsonValueKind.Array)
                        {
                            error = $"ip_redirects {platform.Name} is not a list";
                            return null;
                        }

                        List<OpenPakIpRedirect> rules = [];
                        foreach (JsonElement entry in platform.Value.EnumerateArray())
                        {
                            bool ok = false;
                            bool tcp = false;
                            byte[] fromIp = null, toIp = null;
                            int fromPort = 0, toPort = 0;
                            if (entry.ValueKind == JsonValueKind.Object &&
                                entry.TryGetProperty("from", out JsonElement fromElement) && fromElement.ValueKind == JsonValueKind.String &&
                                entry.TryGetProperty("to", out JsonElement toElement) && toElement.ValueKind == JsonValueKind.String &&
                                entry.TryGetProperty("proto", out JsonElement protoElement) && protoElement.ValueKind == JsonValueKind.String &&
                                (protoElement.GetString() == "tcp" || protoElement.GetString() == "udp") &&
                                TryParseIpv4Endpoint(fromElement.GetString(), out fromIp, out fromPort) &&
                                TryParseIpv4Endpoint(toElement.GetString(), out toIp, out toPort))
                            {
                                ok = true;
                                tcp = protoElement.GetString() == "tcp";
                                if (entry.TryGetProperty("title", out JsonElement titleElement))
                                {
                                    string title = titleElement.ValueKind == JsonValueKind.String ? titleElement.GetString() : null;
                                    ok = title != null && title.Length == 16 && title.All(Uri.IsHexDigit);
                                }

                                if (ok)
                                {
                                    ok = rules.All(rule => rule.Tcp != tcp || !rule.FromIp.AsSpan().SequenceEqual(fromIp) || rule.FromPort != fromPort);
                                }
                            }

                            if (!ok)
                            {
                                error = $"ip_redirects {platform.Name} has a malformed or duplicate entry {entry}";
                                return null;
                            }

                            rules.Add(new OpenPakIpRedirect
                            {
                                FromIp = fromIp,
                                FromPort = fromPort,
                                ToIp = toIp,
                                ToPort = toPort,
                                Tcp = tcp,
                            });
                        }

                        ipRedirects[platform.Name] = rules;
                    }
                }

                string issued = root.TryGetProperty("issued", out JsonElement issuedElement) && issuedElement.ValueKind == JsonValueKind.String
                    ? issuedElement.GetString() ?? string.Empty
                    : string.Empty;

                return new OpenPakCeilingData
                {
                    Version = version,
                    Issued = issued,
                    Platforms = platforms,
                    IpRedirects = ipRedirects,
                };
            }
            catch (Exception ex)
            {
                error = $"payload does not parse: {ex.Message}";
                return null;
            }
        }

        public static bool TryParseIpv4Endpoint(string text, out byte[] ip, out int port)
        {
            ip = null;
            port = 0;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            int colon = text.IndexOf(':');
            if (colon < 0 || text.IndexOf(':', colon + 1) >= 0)
            {
                return false;
            }

            string[] parts = text[..colon].Split('.');
            if (parts.Length != 4)
            {
                return false;
            }

            byte[] address = new byte[4];
            for (int i = 0; i < 4; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part.Length > 3 || (part.Length > 1 && part[0] == '0'))
                {
                    return false;
                }

                int value = 0;
                foreach (char c in part)
                {
                    if (c < '0' || c > '9')
                    {
                        return false;
                    }

                    value = value * 10 + (c - '0');
                }

                if (value > 255)
                {
                    return false;
                }

                address[i] = (byte)value;
            }

            string portText = text[(colon + 1)..];
            if (portText.Length == 0 || portText.Length > 5 || (portText.Length > 1 && portText[0] == '0'))
            {
                return false;
            }

            int p = 0;
            foreach (char c in portText)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }

                p = p * 10 + (c - '0');
            }

            if (p <= 0 || p > 65535)
            {
                return false;
            }

            ip = address;
            port = p;
            return true;
        }

        private static long ReadHighest()
        {
            string text = OpenPakConfig.ReadFile(OpenPakConfig.CeilingVersionPath).Trim();
            return long.TryParse(text, out long value) ? Math.Max(0, value) : 0;
        }

        private static string ReadEnvelope()
        {
            string text = OpenPakConfig.ReadFile(OpenPakConfig.CeilingPath);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static CeilingDecision Decide(string cached, string fetched, long highestAccepted)
        {
            OpenPakCeilingResult result = new()
            {
                Source = OpenPakCeilingSource.BuiltIn,
                Ceiling = CompiledCeiling(),
            };
            string cacheError = string.Empty;
            long accepted = highestAccepted;

            if (cached != null)
            {
                OpenPakCeilingData verified = Verify(cached, out string verifyError);
                if (verified == null)
                {
                    cacheError = $"cached ceiling rejected: {verifyError}";
                }
                else if (verified.Version < highestAccepted)
                {
                    cacheError = $"cached ceiling v{verified.Version} is older than v{highestAccepted} accepted before";
                }
                else
                {
                    result = new OpenPakCeilingResult { Source = OpenPakCeilingSource.Cached, Ceiling = verified };
                    accepted = Math.Max(accepted, verified.Version);
                }
            }

            if (fetched == null)
            {
                return new CeilingDecision
                {
                    Result = new OpenPakCeilingResult
                    {
                        Source = result.Source,
                        Ceiling = result.Ceiling,
                        Error = string.IsNullOrEmpty(cacheError) ? "no answer from openpak.org" : cacheError,
                    },
                    Store = false,
                    HighestAccepted = accepted,
                };
            }

            OpenPakCeilingData fetchedVerified = Verify(fetched, out string fetchedError);
            if (fetchedVerified == null)
            {
                return new CeilingDecision
                {
                    Result = new OpenPakCeilingResult
                    {
                        Source = result.Source,
                        Ceiling = result.Ceiling,
                        Error = $"fetched ceiling rejected: {fetchedError}",
                    },
                    Store = false,
                    HighestAccepted = accepted,
                };
            }

            if (fetchedVerified.Version < accepted)
            {
                return new CeilingDecision
                {
                    Result = new OpenPakCeilingResult
                    {
                        Source = result.Source,
                        Ceiling = result.Ceiling,
                        Error = $"fetched ceiling v{fetchedVerified.Version} is older than v{accepted} accepted before",
                    },
                    Store = false,
                    HighestAccepted = accepted,
                };
            }

            return new CeilingDecision
            {
                Result = new OpenPakCeilingResult
                {
                    Source = OpenPakCeilingSource.Fetched,
                    Ceiling = fetchedVerified,
                    Error = cacheError,
                },
                Store = true,
                HighestAccepted = fetchedVerified.Version,
            };
        }

        private readonly record struct CeilingDecision(
            OpenPakCeilingResult Result,
            bool Store,
            long HighestAccepted);

        public static string FetchEnvelope()
        {
            try
            {
                using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(2) };
                using HttpRequestMessage request = new(HttpMethod.Get, CeilingOrigin + CeilingPath);
                request.Headers.TryAddWithoutValidation("X-OpenPak-Client", OpenPakConfig.ClientHeader());
                using HttpResponseMessage response = client.Send(request);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            catch
            {
                return null;
            }
        }

        public static OpenPakCeilingResult Load(string fetched)
        {
            string cached = ReadEnvelope();
            long highest = ReadHighest();
            CeilingDecision decision = Decide(cached, fetched, highest);

            if (decision.Store)
            {
                OpenPakConfig.WriteAtomically(OpenPakConfig.CeilingPath, fetched);
            }

            if (decision.HighestAccepted > ReadHighest())
            {
                OpenPakConfig.WriteAtomically(OpenPakConfig.CeilingVersionPath, decision.HighestAccepted.ToString());
            }

            if (!string.IsNullOrEmpty(decision.Result.Error) &&
                (fetched != null || decision.Result.Error.StartsWith("cached", StringComparison.Ordinal)))
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network ceiling: {decision.Result.Error}");
            }

            lock (_mutex)
            {
                _current = decision.Result.Ceiling;
            }

            Logger.Info?.Print(LogClass.Application, $"[OpenPak] network ceiling: {SourceName(decision.Result.Source)} v{decision.Result.Ceiling.Version}");
            return decision.Result;
        }

        public static OpenPakCeilingResult Refresh()
        {
            return Load(FetchEnvelope());
        }

        public static OpenPakCeilingData Current
        {
            get
            {
                lock (_mutex)
                {
                    if (_current != null)
                    {
                        return _current;
                    }
                }

                CeilingDecision decision = Decide(ReadEnvelope(), null, ReadHighest());
                lock (_mutex)
                {
                    _current ??= decision.Result.Ceiling;
                    return _current;
                }
            }
        }

        public static string SourceName(OpenPakCeilingSource source)
        {
            return source switch
            {
                OpenPakCeilingSource.Fetched => "fetched",
                OpenPakCeilingSource.Cached => "cached",
                _ => "built-in",
            };
        }

        public static bool NameInFamilies(string host, IReadOnlyList<string> families)
        {
            string name = OpenPakConfig.NormaliseHost(host);
            foreach (string family in families)
            {
                if (family.Length < 2)
                {
                    continue;
                }

                string apex = family[1..];
                if (name == family || name == apex ||
                    (name.Length > family.Length && name.EndsWith(family, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool NameAllowed(string host, string platform)
            => NameInFamilies(host, Current.FamiliesFor(platform));

        public static List<string> FilterToCeiling(OpenPakNetworkProfileData profile, IReadOnlyList<string> families, bool log = true)
        {
            List<string> dropped = [];
            bool Keep(string name, string what)
            {
                if (NameInFamilies(name, families))
                {
                    return true;
                }

                if (log)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] network profile: dropped {what} {name}: outside this platform's ceiling");
                }

                dropped.Add(name);
                return false;
            }

            profile.Suffixes.RemoveAll(name => !Keep(name, "suffix"));
            profile.Exact.RemoveAll(name => !Keep(name, "exact name"));
            profile.Overrides.RemoveAll(pair => !Keep(pair.Name, "override"));
            return dropped;
        }

        public static string EffectiveDigest(OpenPakNetworkProfileData profile)
        {
            List<string> entries = [];
            foreach (string suffix in profile.Suffixes)
            {
                entries.Add("family:" + suffix.ToLowerInvariant());
            }

            foreach (string exact in profile.Exact)
            {
                entries.Add("exact:" + exact.ToLowerInvariant());
            }

            foreach (OpenPakOverride entry in profile.Overrides)
            {
                entries.Add("override:" + entry.Name.ToLowerInvariant() + "=" + entry.Address);
            }

            if (!string.IsNullOrEmpty(profile.ServerAddress))
            {
                entries.Add("address:" + profile.ServerAddress);
            }

            foreach (OpenPakIpRedirect rule in Current.IpRedirectsFor(profile.Platform))
            {
                entries.Add($"ip:{(rule.Tcp ? "tcp" : "udp")}:{rule.FromIp[0]}.{rule.FromIp[1]}.{rule.FromIp[2]}.{rule.FromIp[3]}:{rule.FromPort}=" +
                            $"{rule.ToIp[0]}.{rule.ToIp[1]}.{rule.ToIp[2]}.{rule.ToIp[3]}:{rule.ToPort}");
            }

            entries.Sort(StringComparer.Ordinal);
            string joined = string.Join("\n", entries.Distinct(StringComparer.Ordinal));
            if (joined.Length > 0)
            {
                joined += "\n";
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined))).ToLowerInvariant();
        }

        public static OpenPakIpRedirect IpRedirectFor(byte[] ip, int port, bool tcp, string platform)
        {
            if (ip == null || ip.Length != 4)
            {
                return null;
            }

            foreach (OpenPakIpRedirect rule in Current.IpRedirectsFor(platform))
            {
                if (rule.Tcp == tcp && rule.FromPort == port && rule.FromIp.AsSpan().SequenceEqual(ip))
                {
                    return rule;
                }
            }

            return null;
        }
    }

    /// <summary>Minimal RFC 8032 Ed25519 signature verification for the pinned ceiling key.</summary>
    internal static class Ed25519
    {
        private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * ModInverse(121666));
        private static readonly BigInteger I = BigInteger.ModPow(2, (P - 1) / 4, P);

        private readonly record struct Point(BigInteger X, BigInteger Y);

        private static BigInteger Mod(BigInteger value)
        {
            BigInteger r = value % P;
            return r.Sign < 0 ? r + P : r;
        }

        private static BigInteger ModInverse(BigInteger value)
        {
            BigInteger result = BigInteger.ModPow(Mod(value), P - 2, P);
            return result;
        }

        private static Point Add(Point a, Point b)
        {
            BigInteger x1 = a.X, y1 = a.Y, x2 = b.X, y2 = b.Y;
            BigInteger dxxyy = Mod(D * x1 * x2 * y1 * y2);
            BigInteger x3 = Mod((x1 * y2 + x2 * y1) * ModInverse(1 + dxxyy));
            BigInteger y3 = Mod((y1 * y2 + x1 * x2) * ModInverse(1 - dxxyy));
            return new Point(x3, y3);
        }

        private static Point Multiply(Point point, BigInteger scalar)
        {
            Point result = new(0, 1);
            Point addend = point;
            while (scalar > 0)
            {
                if ((scalar & 1) != 0)
                {
                    result = Add(result, addend);
                }

                addend = Add(addend, addend);
                scalar >>= 1;
            }

            return result;
        }

        private static bool TryDecode(ReadOnlySpan<byte> encoded, out Point point)
        {
            point = default;
            if (encoded.Length != 32)
            {
                return false;
            }

            byte[] copy = encoded.ToArray();
            bool sign = (copy[31] & 0x80) != 0;
            copy[31] &= 0x7f;
            BigInteger y = new BigInteger(copy, isUnsigned: true, isBigEndian: false);
            if (y >= P)
            {
                return false;
            }

            BigInteger y2 = Mod(y * y);
            BigInteger x2 = Mod((y2 - 1) * ModInverse(D * y2 + 1));
            BigInteger x = BigInteger.ModPow(x2, (P + 3) / 8, P);
            if (Mod(x * x - x2) != 0)
            {
                x = Mod(x * I);
            }

            if (Mod(x * x - x2) != 0)
            {
                return false;
            }

            if (x.IsZero && sign)
            {
                return false;
            }

            if (x.IsEven != !sign)
            {
                x = P - x;
            }

            point = new Point(x, y);
            return true;
        }

        private static byte[] BasePointEncoding()
        {
            // y = 4/5 mod p, x sign 0.
            byte[] bytes = new byte[32];
            BigInteger y = Mod(4 * ModInverse(5));
            byte[] raw = y.ToByteArray(isUnsigned: true, isBigEndian: false);
            Array.Copy(raw, bytes, Math.Min(raw.Length, 32));
            return bytes;
        }

        public static bool Verify(byte[] signature, byte[] message, byte[] publicKey)
        {
            if (signature == null || message == null || publicKey == null || signature.Length != 64 || publicKey.Length != 32)
            {
                return false;
            }

            byte[] rBytes = signature.AsSpan(0, 32).ToArray();
            BigInteger s = new BigInteger(signature.AsSpan(32, 32), isUnsigned: true, isBigEndian: false);
            if (s >= L)
            {
                return false;
            }

            if (!TryDecode(publicKey, out Point a) || !TryDecode(rBytes, out Point r))
            {
                return false;
            }

            byte[] hashInput = new byte[64 + message.Length];
            Array.Copy(rBytes, 0, hashInput, 0, 32);
            Array.Copy(publicKey, 0, hashInput, 32, 32);
            Array.Copy(message, 0, hashInput, 64, message.Length);
            byte[] hash = SHA512.HashData(hashInput);
            BigInteger h = new BigInteger(hash, isUnsigned: true, isBigEndian: false) % L;

            Point lhs = Multiply(DecodeBasePoint(), s);
            Point rhs = Add(r, Multiply(a, h));
            return lhs.X == rhs.X && lhs.Y == rhs.Y;
        }

        private static Point DecodeBasePoint()
        {
            TryDecode(BasePointEncoding(), out Point point);
            return point;
        }
    }
}
