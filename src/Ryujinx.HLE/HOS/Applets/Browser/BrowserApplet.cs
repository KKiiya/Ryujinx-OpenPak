using Microsoft.IO;
using Ryujinx.Common;
using Ryujinx.Common.Logging;
using Ryujinx.Common.Memory;
using Ryujinx.HLE.HOS.Services.Am.AppletAE;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Ryujinx.HLE.HOS.Applets.Browser
{
    internal class BrowserApplet : IApplet
    {
        public event EventHandler AppletStateChanged;

        private AppletSession _normalSession;

        private CommonArguments _commonArguments;
        private List<BrowserArgument> _arguments;
        private ShimKind _shimKind;

        private readonly Horizon _system;

        public BrowserApplet(Horizon system)
        {
            _system = system;
        }

        public ResultCode Start(AppletSession normalSession, AppletSession interactiveSession)
        {
            _normalSession = normalSession;

            _commonArguments = IApplet.ReadStruct<CommonArguments>(_normalSession.Pop());

            Logger.Stub?.PrintStub(LogClass.ServiceAm, $"WebApplet version: 0x{_commonArguments.AppletVersion:x8}");

            ReadOnlySpan<byte> webArguments = _normalSession.Pop();

            (_shimKind, _arguments) = BrowserArgument.ParseArguments(webArguments);

            Logger.Stub?.PrintStub(LogClass.ServiceAm, $"Web Arguments: {_arguments.Count}");

            foreach (BrowserArgument argument in _arguments)
            {
                Logger.Stub?.PrintStub(LogClass.ServiceAm, $"{argument.Type}: {argument.GetValue()?.ToString()?.TrimEnd('\0')}");
            }

            string initialUrl = _arguments.Find(a => a.Type == WebArgTLVType.InitialURL)?.GetValue() as string;
            string callbackUrl = _arguments.Find(a => a.Type == WebArgTLVType.CallbackUrl)?.GetValue() as string;
            initialUrl = initialUrl?.Split('\0')[0];
            callbackUrl = callbackUrl?.Split('\0')[0];
            if (_shimKind == ShimKind.Web && _commonArguments.AppletVersion >= 0x80000 &&
                IsPokemonTermsTitle(_system.Device.Processes.ActiveApplication?.ProgramId) &&
                IsPokemonTermsCallback(initialUrl, callbackUrl))
            {
                // Complete the terms applet with its requested callback so Battle Stadium,
                // competition entry and Ranked Battles work without an unavailable browser page.
                _normalSession.Push(BuildPokemonTermsResponse(callbackUrl));
                Logger.Info?.Print(LogClass.ServiceAm, "[Pokémon] Terms page web callback applied (terms acceptance=/agree).");
                AppletStateChanged?.Invoke(this, null);
                return ResultCode.Success;
            }

            // via nn::web::ShowLobbyPage. That SDK path does StartLibraryApplet -> JoinLibraryApplet
            // -> GetLibraryAppletExitReason -> PopFromOutChannel, and ASSERTS the applet output is
            // exactly 0x1010 bytes (sizeof nn::web::LobbyPageReturnValue). The generic web responses
            // below are the wrong size, so the SDK's NN_ABORT_UNLESS fired -> guest Break ->
            // 2162-0001 crash. Push a correctly-sized, zeroed LobbyPageReturnValue (exit reason stays
            // Normal because GetResult()==Success): a clean "lobby closed, no selection" so S2
            // resumes the private lobby instead of crashing.
            if (_shimKind == ShimKind.Lobby)
            {
                // NSO Online Lounge web page (ShimKind.Lobby). Splatoon 2 opens this when VOICE CHAT
                // part of the normal private-battle flow (with voice chat OFF, S2 never launches it
                // and the in-game salon holds fine). We can't render Nintendo's lounge web UI, so just
                // return a valid, correctly-sized (0x1010) LobbyPageReturnValue and complete normally,
                // so S2 cleanly backs out of the voice-chat page instead of crashing (2162-0001) on the
                // SDK's PopFromOutChannel size assert. (LobbyExitReason at offset 0 is informational
                // here; S2 tears the lounge session down regardless once the page closes.)
                Logger.Info?.Print(LogClass.ServiceAm, "[Lobby applet] NSO voice-chat lounge page (not needed for private battle) — showing notice + backing out");

                // Tell the user WHY this happens instead of silently dropping them: the NSO voice-chat
                // lounge needs the Nintendo Switch Online phone app, which isn't available here.
                _system?.Device?.UIHandler?.DisplayMessageDialog(
                    "OpenPak - Voice chat unavailable",
                    "Splatoon 2 voice chat requires the Nintendo Switch Online phone app, which isn't available here.\n\n"
                    + "Go back and TURN OFF voice chat in Splatoon 2, then start your private battle again.");

                _normalSession.Push(new byte[0x1010]);
                AppletStateChanged?.Invoke(this, null);

                return ResultCode.Success;
            }

            // eShop button redirect: games open the "Shop" shim when the user taps the
            // eShop icon. Ryujinx has no real shop, so instead of the no-op stub we open a
            // configurable URL in the host's default browser. Edit "eshop_url.txt" next to
            // Ryujinx.exe to point it anywhere (OpenPak, your own store, or any URL).
            if (_shimKind == ShimKind.Shop)
            {
                OpenNintendoStore(_system);
            }

            if ((_commonArguments.AppletVersion >= 0x80000 && _shimKind == ShimKind.Web) || (_commonArguments.AppletVersion >= 0x30000 && _shimKind == ShimKind.Share))
            {
                List<BrowserOutput> result =
                [
                    new(BrowserOutputType.ExitReason, (uint)WebExitReason.ExitButton)
                ];

                _normalSession.Push(BuildResponseNew(result));
            }
            else
            {
                WebCommonReturnValue result = new()
                {
                    ExitReason = WebExitReason.ExitButton,
                };

                _normalSession.Push(BuildResponseOld(result));
            }

            AppletStateChanged?.Invoke(this, null);

            return ResultCode.Success;
        }

        /// <summary>
        /// [OpenPak] The eShop: the store of the Nintendo website (where games are bought), in
        /// the language of the console, in the computer's browser. "eshop_url.txt" next to
        /// Ryujinx.exe gives another address.
        /// </summary>
        public static void OpenNintendoStore(Horizon system)
        {
            string url = NintendoStoreUrl(system?.State.DesiredLanguageCode ?? 0);

            try
            {
                string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
                string cfg = Path.Combine(exeDir, "eshop_url.txt");

                if (File.Exists(cfg) && File.ReadAllText(cfg).Trim() is { Length: > 0 } content)
                {
                    url = content;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[eShop redirect] config read failed: {ex.Message}");
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

                Logger.Info?.Print(LogClass.ServiceAm, $"[eShop redirect] opened {url} in host browser");
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[eShop redirect] failed to open {url}: {ex.Message}");
            }
        }

        // [OpenPak] The eShop button opens the store of the Nintendo website, in the language of
        // the console.
        private static string NintendoStoreUrl(long languageCode)
        {
            string code = System.Text.Encoding.ASCII.GetString(BitConverter.GetBytes(languageCode)).TrimEnd('\0');

            return code switch
            {
                "ja" => "https://store-jp.nintendo.com/",
                "en-US" => "https://www.nintendo.com/us/store/",
                "fr" => "https://www.nintendo.com/fr-fr/Jeux/Jeux-347085.html",
                "fr-CA" => "https://www.nintendo.com/fr-ca/",
                "de" => "https://www.nintendo.com/de-de/",
                "it" => "https://www.nintendo.com/it-it/",
                "es" => "https://www.nintendo.com/es-es/",
                "es-419" => "https://www.nintendo.com/es-mx/",
                "nl" => "https://www.nintendo.com/nl-nl/",
                "pt" => "https://www.nintendo.com/pt-pt/",
                "pt-BR" => "https://www.nintendo.com/pt-br/",
                "ko" => "https://www.nintendo.com/kr/",
                "zh-TW" or "zh-Hant" or "zh-CN" or "zh-Hans" => "https://www.nintendo.com/tw/",
                _ => "https://www.nintendo.com/en-gb/",
            };
        }

        private static byte[] BuildResponseOld(WebCommonReturnValue result)
        {
            using RecyclableMemoryStream stream = MemoryStreamManager.Shared.GetStream();
            using BinaryWriter writer = new(stream);
            writer.WriteStruct(result);

            return stream.ToArray();
        }
        // Scarlet, Violet and Legends: Z-A.
        internal static bool IsPokemonTermsTitle(ulong? programId) =>
            programId is 0x01008F6008C5E000 or 0x0100A3D008C5C000 or 0x0100F43008C44000;

        internal static bool IsPokemonTermsCallback(string initialUrl, string callbackUrl)
        {
            if (initialUrl == null || callbackUrl == null ||
                !initialUrl.StartsWith("https://battle-", StringComparison.Ordinal))
            {
                return false;
            }
            int pathStart = initialUrl.IndexOf('/', "https://".Length);
            if (pathStart < 0 ||
                !initialUrl[..pathStart].EndsWith(".pokemon-home.com", StringComparison.Ordinal) ||
                !(initialUrl[pathStart..].StartsWith("/scvi/", StringComparison.Ordinal) ||
                  initialUrl[pathStart..].StartsWith("/plza/", StringComparison.Ordinal)))
            {
                return false;
            }
            // Scarlet/Violet (/scvi/) use separate paths for Stadium and competition enrollment;
            // Legends: Z-A's Ranked Battles use /plza/.
            // Honor only a callback on the same origin and in the same page directory.
            string page = initialUrl.Split('?')[0];
            return callbackUrl == page[..page.LastIndexOf('/')] + "/callback";
        }

        internal static byte[] BuildPokemonTermsResponse(string callbackUrl)
        {
            // The callback argument is a URL prefix; accepting the real terms page navigates to /agree.
            if (callbackUrl.EndsWith("/terms/callback", StringComparison.Ordinal) ||
                callbackUrl.EndsWith("/scvi/battle-terms/callback", StringComparison.Ordinal) ||
                callbackUrl.EndsWith("/scvi/competition/callback", StringComparison.Ordinal))
            {
                callbackUrl += "/agree";
            }
            byte[] url = Encoding.UTF8.GetBytes(callbackUrl);
            // The web applet reports the URL length including its NUL terminator.
            byte[] terminatedUrl = new byte[url.Length + 1];
            url.CopyTo(terminatedUrl, 0);
            return BuildResponseNew(ShimKind.Web,
            [
                new(BrowserOutputType.ExitReason, (uint)WebExitReason.LastUrl),
                new(BrowserOutputType.LastUrl, terminatedUrl),
                new(BrowserOutputType.LastUrlSize, (ulong)terminatedUrl.Length),
            ]);
        }

        private byte[] BuildResponseNew(List<BrowserOutput> outputArguments) => BuildResponseNew(_shimKind, outputArguments);

        private static byte[] BuildResponseNew(ShimKind shimKind, List<BrowserOutput> outputArguments)
        {
            using RecyclableMemoryStream stream = MemoryStreamManager.Shared.GetStream();
            using BinaryWriter writer = new(stream);
            writer.WriteStruct(new WebArgHeader
            {
                Count = (ushort)outputArguments.Count,
                ShimKind = shimKind,
            });

            foreach (BrowserOutput output in outputArguments)
            {
                output.Write(writer);
            }

            writer.Write(new byte[0x2000 - writer.BaseStream.Position]);

            return stream.ToArray();
        }
    }
}
