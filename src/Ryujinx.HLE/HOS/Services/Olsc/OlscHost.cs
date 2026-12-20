using System;

namespace Ryujinx.HLE.HOS.Services.Olsc
{
    public static class OlscHost
    {
        public static bool RestoreBeforeLaunch(Switch device, ulong applicationId)
        {
            return OlscTransferQueue.RestoreBeforeLaunch(device, applicationId);
        }

        public static void OnApplicationStarted(Switch device, ulong applicationId)
        {
            OlscTransferQueue.OnApplicationStarted(device, applicationId);
        }

        public static void OnApplicationExited(Switch device, ulong applicationId)
        {
            OlscTransferQueue.OnApplicationExited(device, applicationId);
        }

        public static bool WaitForPending(TimeSpan timeout)
        {
            return OlscTransferQueue.WaitPending(timeout);
        }
    }
}
