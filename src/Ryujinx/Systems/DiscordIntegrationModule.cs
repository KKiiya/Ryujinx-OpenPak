using DiscordRPC;
using Gommon;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Ava.Systems.Configuration;
using Ryujinx.Ava.Systems.PlayReport;
using Ryujinx.Ava.Utilities;
using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.HLE;
using Ryujinx.HLE.Loaders.Processes;
using Ryujinx.Horizon;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Ryujinx.Ava.Systems
{
    public static class DiscordIntegrationModule
    {
        public static Timestamps EmulatorStartedAt { get; set; }
        public static Timestamps GuestAppStartedAt { get; set; }

        private static string VersionString
            => (ReleaseInformation.IsCanaryBuild ? "Canary " : string.Empty) + $"v{ReleaseInformation.Version}";

        private static readonly string _description = ReleaseInformation.IsValid ? VersionString : "dev build";

        private const string ApplicationId = "1293250299716173864";

        // State/Details/Timestamps/Assets/Party/Secrets/Type/StatusDisplay.
        //
        //
        private const string OpenPakApplicationId = "1539653082152050789";

        private const int ApplicationByteLimit = 128;
        private const string Ellipsis = "…";

        private static DiscordRpcClient _discordClient;

        private static string _clientAppId;

        private static RichPresence _discordPresenceMain;
        private static RichPresence _discordPresencePlaying;
        private static ApplicationMetadata _currentApp;

        private static string _currentTitleId = "";

        public static bool HasAssetImage(string titleId) => TitleIDs.DiscordGameAssetKeys.ContainsIgnoreCase(titleId);
        public static bool HasAnalyzer(string titleId) => PlayReports.Analyzer.TitleIds.ContainsIgnoreCase(titleId);

        public static void Initialize()
        {
            _discordPresenceMain = new RichPresence
            {
                Assets = new Assets
                {
                    LargeImageKey = "ryujinx",
                    LargeImageText = TruncateToByteLength(_description)
                },
                Details = "Main Menu",
                State = "Waiting",
                Timestamps = EmulatorStartedAt
            };

            ConfigurationState.Instance.EnableDiscordIntegration.Event += Update;
            TitleIDs.CurrentApplication.Event += (_, e) => Use(e.NewValue);
            HorizonStatic.PlayReport += HandlePlayReport;
            PlayReports.Initialize();

            OpenPakDiscordPresence.Changed += OnPresenceChanged;

            OpenPakCourseWatcher.Changed += OnPresenceChanged;
            Ryujinx.HLE.HOS.HomeMenuStatus.Changed += OnPresenceChanged;
            OpenPakActivity.Changed += OnPresenceChanged;
        }

        /// <summary>[OpenPak] The HOME Menu is not a game: it gets its own wording.</summary>
        private static bool IsHomeMenu(string titleId) =>
            string.Equals(titleId, Ryujinx.HLE.HOS.HomeMenuStatus.ProgramIdText, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(titleId, StarterIdText, StringComparison.OrdinalIgnoreCase);

        /// <summary>The initial setup of the console, started by the HOME Menu on the first launch.</summary>
        private const string StarterIdText = "0100000000001012";

        /// <summary>Second line while on the HOME Menu: the screen the player is on.</summary>
        private static string HomeMenuScreen() => Ryujinx.HLE.HOS.HomeMenuStatus.Applet switch
        {
            string game when game.StartsWith("Application:", StringComparison.Ordinal) => "Playing " + game["Application:".Length..],
            "Homebrew:hbmenu" => "Browsing the homebrew menu",
            string homebrew when homebrew.StartsWith("Homebrew:", StringComparison.Ordinal) => "Running " + homebrew["Homebrew:".Length..] + " (homebrew)",
            "MyPage" => OpenPakActivity.Detail switch
            {
                string friend when friend.StartsWith("Friend:", StringComparison.Ordinal) => "Looking at " + friend["Friend:".Length..] + "'s page",
                "FriendList" => "Browsing the friend list",
                "AddFriend" => "Adding a friend",
                _ => "On their user page",
            },
            "Settings" => "In System Settings",
            "Starter" => "Setting up the console",
            "Error" => "Reading an error message",
            "" when OpenPakActivity.Detail == "NewsArticle" => "Reading OpenPak News",
            "" when OpenPakActivity.Detail == "News" => "Browsing OpenPak News",
            "PhotoViewer" => "Browsing the album",
            "Controller" => "Setting up controllers",
            "SoftwareKeyboard" => "Typing",
            "PlayerSelect" => "Choosing a user",
            "MiiEdit" => "Editing a Mii",
            "LibAppletShop" => "On the eShop",
            "LibAppletWeb" or "LibAppletOff" or "LibAppletWhitelisted" => "Reading a page",
            "NetConnect" => "Connecting to the internet",
            "Cabinet" => "Managing amiibo",
            _ => "Browsing the menu",
        };

        private static void OnPresenceChanged()
        {
            if (_discordClient is null || _discordPresencePlaying is null)
            {
                return;
            }

            ApplyOpenPakPresence(_discordPresencePlaying);
            _discordClient.SetPresence(_discordPresencePlaying);
        }

        private static void Update(object sender, ReactiveEventArgs<bool> evnt)
        {
            if (evnt.OldValue != evnt.NewValue)
            {
                // If the integration was active, disable it and unload everything
                if (evnt.OldValue)
                {
                    _discordClient?.Dispose();

                    _discordClient = null;
                }

                // If we need to activate it and the client isn't active, initialize it
                if (evnt.NewValue && _discordClient == null)
                {
                    OpenClient(GetAppIdFor(_currentTitleId));

                    Use(TitleIDs.CurrentApplication);
                }
            }
        }

        /// <summary>
        ///
        /// </summary>
        private static string GetAppIdFor(string titleId)
        {
            if (string.IsNullOrEmpty(OpenPakApplicationId) || string.IsNullOrEmpty(titleId))
            {
                return ApplicationId;
            }

            if (OpenPakServerOverride.IsCustomServer)
            {
                return ApplicationId;
            }

            return OpenPakIcons.IsCompatible(titleId) ? OpenPakApplicationId : ApplicationId;
        }

        /// <summary>
        /// </summary>
        private static void OpenClient(string appId)
        {
            if (_discordClient is not null && _clientAppId == appId)
            {
                return;
            }

            _discordClient?.Dispose();
            _clientAppId = appId;
            _discordClient = new DiscordRpcClient(
                appId,
                pipe: -1,
                logger: new DiscordRPC.Logging.NullLogger(),
                autoEvents: true,
                client: new OpenPakNamedPipeClient());

            _discordClient.OnPresenceUpdate += (_, e) =>
            {
                if (e.Presence?.Assets is null)
                {
                    return;
                }

                Logger.Info?.Print(LogClass.UI,
                    $"[OpenPak] Discord (app {appId}) kept large_image=\"{e.Presence.Assets.LargeImageID}\" " +
                    $"external={e.Presence.Assets.IsLargeImageKeyExternal}");
            };

            _discordClient.Initialize();
        }

        public static void Use(Optional<string> titleId)
        {
            if (titleId.TryGet(out string tid) && Switch.Shared.Processes.ActiveApplication is not null)
            {
                // Another program in front (a game started from the HOME Menu, or the menu again
                // after it): the presence is made anew, not the previous one kept.
                if (!string.Equals(_currentTitleId, tid ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    _discordPresencePlaying = null;
                }

                _currentTitleId = tid ?? "";

                if (_discordClient is not null)
                {
                    OpenClient(GetAppIdFor(_currentTitleId));
                }

                if (OpenPakIcons.IsCompatible(_currentTitleId))
                {
                    OpenPakDiscordPresence.Start();
                }
                else
                {
                    OpenPakDiscordPresence.Stop();
                }

                if (IsMarioKart(_currentTitleId))
                {
                    OpenPakCourseWatcher.Start();
                }
                else
                {
                    OpenPakCourseWatcher.Stop();
                }

                SwitchToPlayingState(
                    ApplicationLibrary.LoadAndSaveMetaData(tid),
                    Switch.Shared.Processes.ActiveApplication
                );
            }
            else
            {
                _currentTitleId = "";
                OpenPakDiscordPresence.Stop();
                OpenPakCourseWatcher.Stop();

                if (_discordClient is not null)
                {
                    OpenClient(ApplicationId);
                }

                SwitchToMainState();
            }
        }

        private static bool IsMarioKart(string titleId) =>
            titleId is "0100152000022000" or "010075100e8ec000";

        private static RichPresence CreatePlayingState(ApplicationMetadata appMeta, ProcessResult procRes)
        {
            string tid = procRes.ProgramIdText;

            bool onOpenPak = !string.IsNullOrEmpty(OpenPakApplicationId) && _clientAppId == OpenPakApplicationId;
            string largeImage = onOpenPak ? OpenPakIcons.GameUrl(tid) : "";
            if (string.IsNullOrEmpty(largeImage))
            {
                largeImage = onOpenPak ? OpenPakIcons.NetworkUrl() : TitleIDs.GetDiscordGameAsset(tid);
            }

            RichPresence presence = new()
            {
                Assets = new Assets
                {
                    LargeImageKey = largeImage,
                    LargeImageText = TruncateToByteLength($"{appMeta.Title} (v{procRes.DisplayVersion})"),
                    SmallImageKey = onOpenPak ? OpenPakIcons.NetworkUrl() : "ryujinx",
                    SmallImageText = TruncateToByteLength(
                        onOpenPak ? $"OpenPak · {_description}" : _description),
                },
                Details = TruncateToByteLength($"Playing {appMeta.Title}"),
                Timestamps = GuestAppStartedAt ??= Timestamps.Now
            };

            if (IsHomeMenu(tid))
            {
                presence.Details = "On the HOME Menu";
                presence.Assets.LargeImageText = "Nintendo Switch HOME Menu";

                // On the menu, the big picture is the player's own (their OpenPak profile picture).
                if (onOpenPak && OpenPakAccount.Pid != 0)
                {
                    presence.Assets.LargeImageKey = $"{OpenPakEndpoint.Canonical}/static/icon.svg";
                    presence.Assets.LargeImageText = TruncateToByteLength(
                        string.IsNullOrEmpty(OpenPakAccount.Username) ? "Nintendo Switch HOME Menu" : OpenPakAccount.Username);
                    presence.Assets.SmallImageKey = OpenPakIcons.GameUrl(tid) is { Length: > 0 } menu ? menu : OpenPakIcons.NetworkUrl();
                    presence.Assets.SmallImageText = "HOME Menu";
                }
            }

            _gameState = "";
            _defaultState = appMeta.LastPlayed.HasValue && appMeta.TimePlayed.TotalSeconds > 5
                ? $"Total play time: {ValueFormatUtils.FormatTimeSpan(appMeta.TimePlayed)}"
                : "Never played";

            ApplyOpenPakPresence(presence);

            return presence;
        }

        private static string _gameState = "";

        private static string _defaultState = "";

        /// <summary>
        ///
        ///
        /// </summary>
        private static void ApplyOpenPakPresence(RichPresence presence)
        {
            OpenPakDiscordPresence.LobbyState lobby = OpenPakDiscordPresence.Current;

            string lobbyState = "";

            if (lobby is { InLobby: true })
            {
                presence.Party = new Party
                {
                    ID = lobby.Id != 0 ? $"nx-{lobby.Id}" : "nx",
                    Size = lobby.Players,
                    Max = lobby.Max > 0 ? lobby.Max : lobby.Players,
                };

                lobbyState = lobby.StateCode switch
                {
                    "searching" => "Looking for players",
                    "matched" => "In a match",
                    _ => "Online",
                };
            }
            else
            {
                presence.Party = null;
            }

            string course = OpenPakMk8Courses.GetDisplayName(OpenPakCourseWatcher.Current);

            string stateLine = string.Join(" · ",
                new[] { lobbyState, course, _gameState }.Where(m => !string.IsNullOrEmpty(m)));

            if (IsHomeMenu(_currentTitleId))
            {
                stateLine = HomeMenuScreen();
            }

            presence.State = TruncateToByteLength(stateLine.Length > 0 ? stateLine : _defaultState);
        }

        private static void SwitchToPlayingState(ApplicationMetadata appMeta, ProcessResult procRes)
        {
            _discordClient?.SetPresence(_discordPresencePlaying ??= CreatePlayingState(appMeta, procRes));
            _currentApp = appMeta;
        }

        private static void SwitchToMainState()
        {
            _discordClient?.SetPresence(_discordPresenceMain);
            _discordPresencePlaying = null;
            _currentApp = null;
        }

        private static void HandlePlayReport(Horizon.Prepo.Types.PlayReport playReport)
        {
            if (_discordClient is null)
                return;
            if (!TitleIDs.CurrentApplication.Value.HasValue)
                return;
            if (_discordPresencePlaying is null)
                return;

            FormattedValue formattedValue =
                PlayReports.Analyzer.Format(TitleIDs.CurrentApplication.Value, _currentApp, playReport);

            if (!formattedValue.Handled)
                return;
            

            
            try // New format that attempts to deserialize json, and if it fails (using old method)...
            {
                Dictionary<string, string> outDictionary = JsonSerializer.Deserialize<Dictionary<string, string>>(formattedValue.FormattedString);
                
                _discordPresencePlaying.Details = TruncateToByteLength(
                    outDictionary["Details"].IsNullOrEmpty()
                        ? $"Playing {_currentApp.Title}"
                        : outDictionary["Details"]
                );
            
                _gameState = outDictionary["State"].IsNullOrEmpty() ? "" : outDictionary["State"];
            }
            catch // Utilize original code
            {
                _discordPresencePlaying.Details = TruncateToByteLength(
                    formattedValue.Reset
                        ? $"Playing {_currentApp.Title}"
                        : formattedValue.FormattedString
                );
            }

            _defaultState = $"Total play time: {ValueFormatUtils.FormatTimeSpan(_currentApp.TimePlayed)}";
            ApplyOpenPakPresence(_discordPresencePlaying);

            if (_discordClient.CurrentPresence.Details.Equals(_discordPresencePlaying.Details) && _discordClient.CurrentPresence.State.Equals(_discordPresencePlaying.State))
                return; //don't trigger an update if the set presence Details are identical to current

            _discordClient.SetPresence(_discordPresencePlaying);
            Logger.Info?.Print(LogClass.UI, "Updated Discord RPC based on a supported play report.");
        }

        public static string PrepareMultilineRpcString(string line1 = "", string line2 = "")
        {
            Dictionary<string, string> rpcdict = new() { { "Details", line1 }, {"State", line2} };
            return JsonSerializer.Serialize(rpcdict);
        }

        private static string TruncateToByteLength(string input)
        {
            if (Encoding.UTF8.GetByteCount(input) <= ApplicationByteLimit)
            {
                return input;
            }

            // Find the length to trim the string to guarantee we have space for the trailing ellipsis.
            int trimLimit = ApplicationByteLimit - Encoding.UTF8.GetByteCount(Ellipsis);

            // Make sure the string is long enough to perform the basic trim.
            // Amount of bytes != Length of the string
            if (input.Length > trimLimit)
            {
                // Basic trim to best case scenario of 1 byte characters.
                input = input[..trimLimit];
            }

            while (Encoding.UTF8.GetByteCount(input) > trimLimit)
            {
                // Remove one character from the end of the string at a time.
                input = input[..^1];
            }

            return input.TrimEnd() + Ellipsis;
        }

        public static void Exit()
        {
            _discordClient?.Dispose();
        }
    }
}
