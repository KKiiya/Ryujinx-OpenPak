using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ryujinx.HLE.HOS.Services.Nifm.StaticService.Types
{
    [StructLayout(LayoutKind.Sequential)]
    struct IpV4Address
    {
        public uint Address;

        public IpV4Address(IPAddress address)
        {
            if (address == null)
            {
                Address = 0;
                return;
            }

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                Address = 0;
                return;
            }

            Address = BitConverter.ToUInt32(address.GetAddressBytes());
        }
    }
}
