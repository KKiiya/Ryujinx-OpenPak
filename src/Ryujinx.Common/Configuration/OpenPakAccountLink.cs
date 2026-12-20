using Ryujinx.OpenPak;
using System;
using System.Threading.Tasks;

namespace Ryujinx.Common.Configuration
{
    /// <summary>Hooks between the emulated console's account link flow and the OpenPak account UI.</summary>
    public static class OpenPakAccountLink
    {
        public static Func<Task<(bool ok, string error)>> SignIn { get; set; }
        public static Func<byte[]> Picture { get; set; }
        public static bool SignedIn { get; set; }
        public static bool AlreadyRegistered { get; set; }

        public static string Email()
        {
            return OpenPakAccount.IsLinked ? OpenPakWebAccount.Email : string.Empty;
        }

        public static void Prepare()
        {
        }
    }
}
