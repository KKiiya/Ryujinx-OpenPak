using System.Net;
using System.Runtime.InteropServices;

namespace Ryujinx.HLE.HOS.Services.Nifm.StaticService.Types
{
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 9)]
    struct DnsSetting
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool IsDynamicDnsEnabled;
        public IpV4Address PrimaryDns;
        public IpV4Address SecondaryDns;

        public DnsSetting()
        {
            IsDynamicDnsEnabled = true;
            PrimaryDns = new IpV4Address(IPAddress.Parse("1.1.1.1"));
            SecondaryDns = new IpV4Address(IPAddress.Parse("1.0.0.1"));
        }
    }
}
