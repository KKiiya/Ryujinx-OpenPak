using System.Collections.Concurrent;
using System.Net;
using System.Threading;

namespace Ryujinx.HLE.HOS.Applets.Browser
{
    /// <summary>
    /// How the browser of the console reaches the pages served by the emulator. It refuses the loopback
    /// addresses, so while a page is served, the name of its host resolves to an address that is never
    /// routed (RFC 5737), and connections to it end on the loopback.
    /// </summary>
    internal static class LocalPageAddress
    {
        private const int HttpsPort = 443;

        private sealed record Page(string Host, IPAddress Address, int Port);

        private static readonly ConcurrentDictionary<int, Page> _pages = new();
        private static int _lastAddress;

        /// <param name="port">The port of the loopback where the page is served</param>
        /// <param name="host">The name of the page's host</param>
        public static void Add(int port, string host)
        {
            byte last = (byte)(1 + (uint)Interlocked.Increment(ref _lastAddress) % 254);

            _pages[port] = new Page(host, new IPAddress([192, 0, 2, last]), port);
        }

        public static void Remove(int port) => _pages.TryRemove(port, out _);

        public static bool TryResolve(string host, out IPAddress address)
        {
            foreach (Page page in _pages.Values)
            {
                if (page.Host == host)
                {
                    address = page.Address;

                    return true;
                }
            }

            address = null;

            return false;
        }

        /// <summary>
        /// The real end point of a page being served, false for any other address or port.
        /// </summary>
        public static bool TryRedirect(IPEndPoint endPoint, out IPEndPoint local)
        {
            bool mapped = endPoint.Address.IsIPv4MappedToIPv6;
            IPAddress address = mapped ? endPoint.Address.MapToIPv4() : endPoint.Address;

            foreach (Page page in _pages.Values)
            {
                if (page.Address.Equals(address) && endPoint.Port == HttpsPort)
                {
                    local = new IPEndPoint(mapped ? IPAddress.Loopback.MapToIPv6() : IPAddress.Loopback, page.Port);

                    return true;
                }
            }

            local = null;

            return false;
        }
    }
}
