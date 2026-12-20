using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ryujinx.HLE.HOS.Services.Nifm.StaticService.Types
{
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 0xd)]
    struct IpAddressSetting
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool IsDhcpEnabled;
        public IpV4Address Address;
        public IpV4Address IPv4Mask;
        public IpV4Address GatewayAddress;

        public IpAddressSetting(IPAddress address, IPAddress mask, IPAddress gateway)
        {
            IsDhcpEnabled = true;
            Address = new IpV4Address(address);
            IPv4Mask = new IpV4Address(mask);
            GatewayAddress = new IpV4Address(gateway);
        }

        public IpAddressSetting(IPInterfaceProperties interfaceProperties, UnicastIPAddressInformation unicastIPAddressInformation)
        {
            IsDhcpEnabled = true;
            Address = new IpV4Address(unicastIPAddressInformation.Address);
            IPv4Mask = new IpV4Address(unicastIPAddressInformation.IPv4Mask);

            IPAddress gateway = null;
            foreach (GatewayIPAddressInformation entry in interfaceProperties.GatewayAddresses)
            {
                IPAddress candidate = entry.Address;

                if (candidate.IsIPv4MappedToIPv6)
                {
                    candidate = candidate.MapToIPv4();
                }

                if (candidate.AddressFamily == AddressFamily.InterNetwork && !candidate.Equals(IPAddress.Any))
                {
                    gateway = candidate;
                    break;
                }
            }

            GatewayAddress = new IpV4Address(gateway);
        }
    }
}
