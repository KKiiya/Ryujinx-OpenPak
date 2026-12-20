namespace Ryujinx.Ava.Systems
{
    internal static class OpenPakIcons
    {
        private const string Base = "https://openpak.org/static/";

        public static string NetworkUrl() => Base + "openpak.png";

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

            return titleId.ToLowerInvariant() switch
            {
                "0100152000022000" => Base + "mk8dx.png",
                "0100000000001000" => "https://openpak.org/titles/icon/0100000000001000", // HOME Menu
                "0100c2500fc20000" => Base + "s3.png",

                // https://discord.com/api/v9/oauth2/applications/1293250299716173864/assets
                "01006a800016e000" => CdnBase + "1294426132443304009.png", // Super Smash Bros. Ultimate
                "0100f8f0000a2000" or "01003bc0000a0000" or "01003c700009c000" or "01003c700009c800"
                    => CdnBase + "1303889283886743672.png",               // Splatoon 2 (EU/US/JP)
                "01006f8002326000" => CdnBase + "1504264568413880352.png", // Animal Crossing: New Horizons
                "0100dca0064a6000" => CdnBase + "1294777186720677953.png", // Luigi's Mansion 3
                "0100bde00862a000" => CdnBase + "1298165266550882344.png", // Mario Tennis Aces

                _ => "",
            };
        }

        private const string CdnBase = "https://cdn.discordapp.com/app-assets/1293250299716173864/";
    }
}
