using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Applets.Browser;
using Ryujinx.HLE.HOS.Services.Sockets.Nsd;
using Ryujinx.OpenPak;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Net;
using System.Net.Sockets;

namespace Ryujinx.HLE.HOS.Services.Sockets.Sfdnsres.Proxy
{
    class DnsMitmResolver
    {
        private const string HostsFilePath = "/atmosphere/hosts/default.txt";

        private static DnsMitmResolver _instance;
        public static DnsMitmResolver Instance => _instance ??= new DnsMitmResolver();

        private readonly Dictionary<string, IPAddress> _mitmHostEntries = new();

        // Reverse map IP -> last hostname redirected to it, so guest TLS opened by IP can still
        // send the SNI the OpenPak edge routes on.
        public static readonly ConcurrentDictionary<string, string> LastHostForIp = new();

        // Some online clients lose the address while unpacking the addrinfo and connect to
        // 0.0.0.0 with only the port left. Remember the last redirect per port so the fallback
        // cannot send a service connection to another title's server.
        public static readonly ConcurrentDictionary<int, IPAddress> RedirectByPort = new();

        public static void RecordRedirect(int port, IPAddress ip)
        {
            if (ip != null && port > 0)
            {
                RedirectByPort[port] = ip;
            }
        }

        public static IPAddress RedirectForPort(int port)
        {
            return RedirectByPort.TryGetValue(port, out IPAddress ip) ? ip : null;
        }

        public static IPAddress OpenPakServerAddress
        {
            get
            {
                string server = OpenPakNetwork.ConsoleServer();
                return IPAddress.TryParse(server, out IPAddress address) ? address : null;
            }
        }

        private static readonly string[] BuiltInBlockedFamilies =
        [
            ".nintendo.net", ".nintendo.com", ".nintendo.co.jp", ".nintendo-europe.com",
            ".nintendowifi.net", ".nintendoswitch.com", ".nintendoswitch.cn", ".nintendo.jp",
        ];

        private static readonly string[] BuiltInBlockedSubstrings =
        [
            "srv.nintendo.net", "nintendo.es", "nintendowifi.net", "nintendo-europe.com",
            "nintendo.com.hk", "nintendo.com.au", "nintendo.co.kr", "nintendo.co.uk",
            "nintendo.co.jp", "nintendo.co.nz", "nintendo.co.za", "nintendo.com",
            "nintendo.jp", "nintendo.tw", "nintendo.at", "nintendo.be", "nintendo.dk",
            "nintendo.de", "nintendo.fi", "nintendo.fr", "nintendo.gr", "nintendo.hu",
            "nintendo.it", "nintendo.nl", "nintendo.no", "nintendo.pt", "nintendo.ru",
            "nintendo.ch", "nintendo.se", "nintendoswitch.com.cn", "nintendoswitch.com",
            "sun.hac.lp1.d4c.nintendo.net", "phoenix-api.wbagora.com", "battle.net",
            "microsoft.com", "mojang.com", "xboxlive.com", "api.epicgames.dev",
            "minecraftservices.com", "508223012e5a5ff19f30a391b2bdadc0.my.2k.com",
        ];

        private static bool IsBuiltInBlocked(string host)
        {
            foreach (string family in BuiltInBlockedFamilies)
            {
                string apex = family[1..];
                if (host == apex || host == family || host.EndsWith(family, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            foreach (string part in BuiltInBlockedSubstrings)
            {
                if (host.Contains(part, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static int CountWildcards(string s)
        {
            int count = 0;
            foreach (char c in s)
            {
                if (c == '*' || c == '?')
                {
                    count++;
                }
            }

            return count;
        }

        private static bool IsMoreSpecific(string candidate, string current)
        {
            int candidateWildcards = CountWildcards(candidate);
            int currentWildcards = CountWildcards(current);
            if (candidateWildcards != currentWildcards)
            {
                return candidateWildcards < currentWildcards;
            }

            return candidate.Length > current.Length;
        }

        public void ReloadEntries(ServiceCtx context)
        {
            string sdPath = FileSystem.VirtualFileSystem.GetSdCardPath();
            string filePath = FileSystem.VirtualFileSystem.GetFullPath(sdPath, HostsFilePath);

            _mitmHostEntries.Clear();

            if (!File.Exists(filePath))
            {
                return;
            }

            using FileStream fileStream = File.Open(filePath, FileMode.Open, FileAccess.Read);
            using StreamReader reader = new(fileStream);
            while (!reader.EndOfStream)
            {
                string line = reader.ReadLine();
                if (line == null)
                {
                    break;
                }

                if (line.StartsWith('#') || line.Trim().Length == 0)
                {
                    continue;
                }

                string[] entry = line.Split([' ', '\t'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (entry.Length < 2)
                {
                    Logger.Warning?.PrintMsg(LogClass.ServiceBsd, $"Invalid entry in hosts file: {line}");
                    continue;
                }

                if (!IPAddress.TryParse(entry[0], out IPAddress address))
                {
                    Logger.Warning?.PrintMsg(LogClass.ServiceBsd, $"Failed to parse IP address in hosts file: {entry[0]}");
                    continue;
                }

                for (int i = 1; i < entry.Length; i++)
                {
                    entry[i] = entry[i].Replace("%", IManager.NsdSettings.Environment);
                }

                foreach (string hostname in entry[1..])
                {
                    _mitmHostEntries[OpenPakConfig.NormaliseHost(hostname)] = address;
                }
            }
        }

        public bool IsHostMitmd(string host)
        {
            string name = OpenPakConfig.NormaliseHost(host);
            if (_mitmHostEntries.ContainsKey(name))
            {
                return true;
            }

            foreach (string pattern in _mitmHostEntries.Keys)
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, name))
                {
                    return true;
                }
            }

            return OpenPakNetwork.RedirectFor(name) != null;
        }

        private bool TryResolveHostsFile(string host, out IPAddress address)
        {
            if (_mitmHostEntries.TryGetValue(host, out address))
            {
                return true;
            }

            string bestPattern = null;
            IPAddress bestAddress = null;
            foreach (KeyValuePair<string, IPAddress> entry in _mitmHostEntries)
            {
                if (FileSystemName.MatchesSimpleExpression(entry.Key, host))
                {
                    if (bestPattern == null || IsMoreSpecific(entry.Key, bestPattern))
                    {
                        bestPattern = entry.Key;
                        bestAddress = entry.Value;
                    }
                }
            }

            address = bestAddress;
            return bestPattern != null;
        }

        private static IPHostEntry HostEntryFor(string host, IPAddress address)
        {
            LastHostForIp[address.ToString()] = host;
            return new IPHostEntry
            {
                AddressList = [address],
                HostName = host,
                Aliases = [],
            };
        }

        public IPHostEntry ResolveAddress(string host)
        {
            string name = OpenPakConfig.NormaliseHost(host);

            if (IPAddress.TryParse(name, out IPAddress literal))
            {
                return new IPHostEntry
                {
                    AddressList = [literal],
                    HostName = name,
                    Aliases = [],
                };
            }

            if (LocalPageAddress.TryResolve(name, out IPAddress pageAddress))
            {
                return HostEntryFor(name, pageAddress);
            }

            if (TryResolveHostsFile(name, out IPAddress hostsAddress))
            {
                return HostEntryFor(name, hostsAddress);
            }

            OpenPakGuestName decision = OpenPakNetwork.ResolveGuestName(name);
            if (decision.Kind == OpenPakGuestNameKind.Redirect && IPAddress.TryParse(decision.Address, out IPAddress redirected))
            {
                return HostEntryFor(name, redirected);
            }

            if (decision.Kind == OpenPakGuestNameKind.Blocked || IsBuiltInBlocked(name))
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }

            try
            {
                return Dns.GetHostEntry(name);
            }
            catch (SocketException)
            {
                throw;
            }
        }
    }
}
