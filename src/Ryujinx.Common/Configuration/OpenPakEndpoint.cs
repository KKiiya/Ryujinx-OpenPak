using System;

namespace Ryujinx.Common.Configuration
{
    /// <summary>Single source for the OpenPak website origin used by legacy callers.</summary>
    public static class OpenPakEndpoint
    {
        public const string Canonical = "https://openpak.org";

        public static string BaseUrl()
        {
            return Ryujinx.OpenPak.OpenPakNetworkProfile.Site().TrimEnd('/');
        }
    }
}
