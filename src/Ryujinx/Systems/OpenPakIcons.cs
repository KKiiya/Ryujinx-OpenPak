namespace Ryujinx.Ava.Systems
{
    internal static class OpenPakIcons
    {
        private const string Base = "https://openpak.org/titles/icon/";

        // Discord Rich Presence asset key on the OpenPak application. The logo is supplied
        // from Logo_OpenPak.png in the Discord developer portal (Rich Presence > Art Assets).
        public static string NetworkUrl() => "openpak";

        public static bool IsCompatible(string titleId)
        {
            if (string.IsNullOrEmpty(titleId))
            {
                return false;
            }

            return titleId.ToLowerInvariant() switch
            {
                "0100152000022000"                                              // Mario Kart 8 Deluxe
                    or "01006a800016e000"                                       // Super Smash Bros. Ultimate
                    or "0100f8f0000a2000" or "01003bc0000a0000" or "01003c700009c000" or "01003c700009c800" // Splatoon 2 (EU/US/JP)
                    or "01006f8002326000"                                       // Animal Crossing: New Horizons
                    or "0100dca0064a6000"                                       // Luigi's Mansion 3
                    or "0100c2500fc20000"                                       // Splatoon 3
                    or "01006bd001e06000"                                       // Minecraft
                    or "01009b500007c000"                                       // ARMS
                    or "0100bde00862a000"                                       // Mario Tennis Aces
                    or "0100000000001000"                                       // HOME Menu
                    => true,
                _ => false,
            };
        }

        public static string GameUrl(string titleId)
        {
            if (string.IsNullOrEmpty(titleId))
            {
                return "";
            }

            string id = titleId.ToLowerInvariant();
            if (id == "0100000000001000")
            {
                return ""; // HOME Menu uses the OpenPak logo asset instead.
            }

            return IsCompatible(id) ? Base + id.ToUpperInvariant() : "";
        }
    }
}
