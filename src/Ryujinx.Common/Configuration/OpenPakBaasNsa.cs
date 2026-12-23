using System;
using System.Globalization;

namespace Ryujinx.Common.Configuration
{
    /// <summary>Network service account id used for titles that compare it with BAAS.</summary>
    public static class OpenPakBaasNsa
    {
        public const ulong AcnhProgramId = 0x01006F8002326000UL;

        public static bool Enabled => true;

        public static bool TitleUsesBaasNsa(ulong programId) => programId == AcnhProgramId;

        public static bool TitleUsesBaasNsa(string titleId)
            => ulong.TryParse(titleId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong id) && TitleUsesBaasNsa(id);

        public static ulong Get()
        {
            if (!OpenPakAccount.IsLinked || OpenPakAccount.OnlineBlocked)
            {
                return 0;
            }

            return OpenPakAccount.Pid;
        }

        public static ulong ParseHex(string value)
        {
            value = value?.Trim() ?? "";
            return value.Length == 16 &&
                   ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong v)
                ? v
                : 0;
        }

        public static ulong Choose(ulong programId, ulong pid, ulong baasNsa)
            => TitleUsesBaasNsa(programId) && baasNsa != 0 ? baasNsa : pid;
    }
}
