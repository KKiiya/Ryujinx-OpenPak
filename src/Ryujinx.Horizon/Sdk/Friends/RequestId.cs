using System.Runtime.InteropServices;

namespace Ryujinx.Horizon.Sdk.Friends
{
    [StructLayout(LayoutKind.Sequential, Size = 0x8, Pack = 0x8)]
    struct RequestId
    {
        // [OpenPak] The account (PID) the request comes from or goes to.
        public ulong Id;
    }
}
