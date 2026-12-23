using Gommon;
using Avalonia.Media;
using LibHac.Common;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using LibHac.Loader;
using LibHac.Ns;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.Systems.PlayReport;
using Ryujinx.Ava.Utilities;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.Loaders.Processes.Extensions;
using Ryujinx.Ava.UI.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace Ryujinx.Ava.Systems.AppLibrary
{
    // [OpenPak] INotifyPropertyChanged is implemented for ONE reason: the live "N players
    // online" badge. Everything else here is set once at scan time, but the player count changes
    // while the list is on screen, and a plain property would bind once and never update.
    public partial class ApplicationData : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

        private int _openpakPlayersOnline;

        /// <summary>
        /// [OpenPak] Players currently online for this title, pushed by OpenPakOnlineCounts.
        /// </summary>
        [JsonIgnore]
        public int OpenPakPlayersOnline
        {
            get => _openpakPlayersOnline;
            set
            {
                if (_openpakPlayersOnline == value)
                {
                    return;
                }

                _openpakPlayersOnline = value;
                NotifyOpenPakPlayerBadge();
            }
        }

        private bool _isOpenPakServerAvailable;

        /// <summary>
        /// [OpenPak] True when the live online-count feed includes this title.
        /// </summary>
        [JsonIgnore]
        public bool IsOpenPakServerAvailable
        {
            get => _isOpenPakServerAvailable;
            set
            {
                if (_isOpenPakServerAvailable == value)
                {
                    return;
                }

                _isOpenPakServerAvailable = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsOpenPakServerAvailable)));
            }
        }

        /// <summary>[OpenPak] Hide the badge entirely at zero rather than showing "0 online".</summary>
        [JsonIgnore]
        public bool HasOpenPakPlayersOnline => _openpakPlayersOnline > 0;

        private static readonly IBrush OpenPakOnlineBrush = new SolidColorBrush(Color.Parse("#33E86B"));
        private static readonly IBrush OpenPakUnsupportedBrush = new SolidColorBrush(Color.Parse("#FF6B6B"));
        private static readonly IBrush OpenPakOnlineBackground = new SolidColorBrush(Color.FromArgb(0x18, 0x33, 0xE8, 0x6B));
        private static readonly IBrush OpenPakUnsupportedBackground = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0x6B, 0x6B));

        /// <summary>[OpenPak] Hardcoded online titles and titles present in the public Switch catalogue.</summary>
        [JsonIgnore]
        public bool HasOpenPakSupport => IsOpenPakCompatible || _serviceListing != null;

        /// <summary>[OpenPak] Every game shows a player-count box once the catalogue state is known.</summary>
        [JsonIgnore]
        public bool ShowOpenPakPlayersCount => !OpenPakGames.IsSystemProgram(IdString) && (HasOpenPakSupport || IsServiceCatalogLoaded);

        [JsonIgnore]
        public IBrush OpenPakPlayersBrush => HasOpenPakSupport ? OpenPakOnlineBrush : OpenPakUnsupportedBrush;

        [JsonIgnore]
        public IBrush OpenPakPlayersBackground => HasOpenPakSupport ? OpenPakOnlineBackground : OpenPakUnsupportedBackground;

        /// <summary>[OpenPak] Localised "N players online" / "1 player online", or the red no-support message.</summary>
        [JsonIgnore]
        public string OpenPakPlayersText => HasOpenPakSupport
            ? LocaleManager.Instance.UpdateAndGetDynamicValue(
                _openpakPlayersOnline == 1
                    ? LocaleKeys.Dialog_OpenPak_PlayerOnlineFormat
                    : LocaleKeys.Dialog_OpenPak_PlayersOnlineFormat,
                _openpakPlayersOnline)
            : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NoOnlineSupportYet];

        /// <summary>[OpenPak] Compact text for cover badges: number when supported, message otherwise.</summary>
        [JsonIgnore]
        public string OpenPakPlayersBoxText => HasOpenPakSupport
            ? _openpakPlayersOnline.ToString()
            : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NoOnlineSupportYet];

        internal void NotifyOpenPakPlayerBadge()
        {
            foreach (string property in new[]
            {
                nameof(OpenPakPlayersOnline), nameof(OpenPakPlayersText), nameof(OpenPakPlayersBoxText),
                nameof(HasOpenPakPlayersOnline), nameof(ShowOpenPakPlayersCount), nameof(HasOpenPakSupport),
                nameof(OpenPakPlayersBrush), nameof(OpenPakPlayersBackground), nameof(HasServicePlayersCount),
            })
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(property));
            }
        }

        // [OpenPak] Friends currently playing THIS game, shown as overlapping round avatars on the
        // right of the game row (Discord-style). Pushed by OpenPakFriendActivity, capped at 5.
        private readonly ObservableCollection<OpenPakFriendModel> _friendsInGame = [];

        [JsonIgnore]
        public ObservableCollection<OpenPakFriendModel> FriendsInGame => _friendsInGame;

        [JsonIgnore]
        public bool HasFriendsInGame => _friendsInGame.Count > 0;

        /// <summary>[OpenPak] Replace the friends-in-this-game set (UI thread) and refresh the row.
        /// The ObservableCollection notifies the avatars itself; HasFriendsInGame needs a manual raise.</summary>
        public void SetFriendsInGame(List<OpenPakFriendModel> friends)
        {
            _friendsInGame.Clear();
            if (friends != null)
            {
                foreach (OpenPakFriendModel f in friends)
                {
                    _friendsInGame.Add(f);
                }
            }

            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasFriendsInGame)));
        }

        // tooltip of the player-count badge, so it never truncates beyond the 5 avatar cap.
        private readonly ObservableCollection<OpenPakFriendModel> _allFriendsInGame = [];

        [JsonIgnore]
        public ObservableCollection<OpenPakFriendModel> AllFriendsInGame => _allFriendsInGame;

        [JsonIgnore]
        public bool HasAllFriendsInGame => _allFriendsInGame.Count > 0;

        [JsonIgnore]
        public string FriendsPlayingCountText =>
            LocaleManager.Instance.UpdateAndGetDynamicValue(
                LocaleKeys.Dialog_OpenPak_FriendsPlayingFormat, _allFriendsInGame.Count);

        /// <summary>[OpenPak] Replace the uncapped friends set (UI thread) and refresh the tooltip.</summary>
        public void SetAllFriendsInGame(List<OpenPakFriendModel> friends)
        {
            _allFriendsInGame.Clear();
            if (friends != null)
            {
                foreach (OpenPakFriendModel f in friends)
                {
                    _allFriendsInGame.Add(f);
                }
            }

            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasAllFriendsInGame)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FriendsPlayingCountText)));
        }

        public bool Favorite { get; set; }
        public bool HasIndependentConfiguration { get; set; }
        public byte[] Icon { get; set; }
        public string Name { get; set; } = "Unknown";

        private ulong _id;

        public ulong Id
        {
            get => _id;
            set
            {
                _id = value;

                Compatibility = CompatibilityDatabase.Find(value);
                RichPresenceSpec = PlayReports.Analyzer.TryGetSpec(IdString, out GameSpec gameSpec)
                    ? gameSpec
                    : default(Optional<GameSpec>);
            }
        }
        public Optional<GameSpec> RichPresenceSpec { get; set; }

        public string Developer { get; set; } = "Unknown";
        public string Version { get; set; } = "0";
        public int PlayerCount { get; set; }
        public int GameCount { get; set; }

        public bool HasLdnGames => PlayerCount != 0 && GameCount != 0;

        public bool HasRichPresenceAsset => DiscordIntegrationModule.HasAssetImage(IdString);
        public bool HasDynamicRichPresenceSupport => RichPresenceSpec.HasValue;

        public TimeSpan TimePlayed { get; set; }
        public DateTime? LastPlayed { get; set; }
        public string FileExtension { get; set; }
        public long FileSize { get; set; }
        public string Path { get; set; }
        public BlitStruct<ApplicationControlProperty> ControlHolder { get; set; }

        public bool HasControlHolder => ControlHolder.ByteSpan.Length > 0 && !ControlHolder.ByteSpan.IsZeros();

        public string TimePlayedString => ValueFormatUtils.FormatTimeSpan(TimePlayed);

        public bool HasPlayedPreviously => TimePlayed.TotalSeconds > 1;

        public string LastPlayedString => ValueFormatUtils.FormatDateTime(LastPlayed)?.Replace(" ", "\n");

        public string FileSizeString => ValueFormatUtils.FormatFileSize(FileSize);

        public Optional<CompatibilityEntry> Compatibility { get; private set; }

        public bool HasPlayabilityInfo => Compatibility.HasValue;

        public string LocalizedStatus => Compatibility.Convert(x => x.LocalizedStatus);

        public bool HasCompatibilityLabels => !FormattedCompatibilityLabels.Equals(string.Empty);

        public string FormattedCompatibilityLabels
            => Compatibility.Convert(x => x.FormattedIssueLabels).OrElse(string.Empty);

        public LocaleKeys? PlayabilityStatus => Compatibility.Convert(x => x.Status).OrElse(null);

        public bool HasPtcCacheFiles
        {
            get
            {
                DirectoryInfo mainDir = new(System.IO.Path.Combine(AppDataManager.GamesDirPath, IdString, "cache", "cpu", "0"));
                DirectoryInfo backupDir = new(System.IO.Path.Combine(AppDataManager.GamesDirPath, IdString, "cache", "cpu", "1"));

                return (mainDir.Exists && (mainDir.EnumerateFiles("*.cache").Any() || mainDir.EnumerateFiles("*.info").Any())) ||
                       (backupDir.Exists && (backupDir.EnumerateFiles("*.cache").Any() || backupDir.EnumerateFiles("*.info").Any()));
            }
        }

        public bool HasShaderCacheFiles
        {
            get
            {
                DirectoryInfo shaderCacheDir = new(System.IO.Path.Combine(AppDataManager.GamesDirPath, IdString, "cache", "shader"));

                if (!shaderCacheDir.Exists) return false;

                return shaderCacheDir.EnumerateDirectories("*").Any() || 
                       shaderCacheDir.GetFiles("*.toc").Length != 0 || 
                       shaderCacheDir.GetFiles("*.data").Length != 0 ||
                       shaderCacheDir.GetFiles("pipeline.cache*").Length != 0;
            }
        }

        public string LocalizedStatusTooltip =>
            Compatibility.Convert(x =>
#pragma warning disable CS8509 // It is exhaustive for all possible values this can contain.
                LocaleManager.Instance[x.Status switch
#pragma warning restore CS8509
                {
                    LocaleKeys.CompatibilityListPlayable => LocaleKeys.CompatibilityListPlayableTooltip,
                    LocaleKeys.CompatibilityListIngame => LocaleKeys.CompatibilityListIngameTooltip,
                    LocaleKeys.CompatibilityListMenus => LocaleKeys.CompatibilityListMenusTooltip,
                    LocaleKeys.CompatibilityListBoots => LocaleKeys.CompatibilityListBootsTooltip,
                    LocaleKeys.CompatibilityListNothing => LocaleKeys.CompatibilityListNothingTooltip,
                }]
            ).OrElse(string.Empty);


        [JsonIgnore] public string IdString => Id.ToString("x16");

        [JsonIgnore] public ulong IdBase => Id & ~0x1FFFUL;

        [JsonIgnore] public string IdBaseString => IdBase.ToString("x16");

        public static string GetBuildId(VirtualFileSystem virtualFileSystem, IntegrityCheckLevel checkLevel, string titleFilePath)
        {
            string moduleId = GetMainModuleId(virtualFileSystem, checkLevel, titleFilePath);

            return moduleId.Length == 0 ? moduleId : moduleId[..16];
        }

        // [OpenPak] Full 32-byte build ID of the main NSO (64 hex digits), with the selected update applied.
        public static string GetMainModuleId(VirtualFileSystem virtualFileSystem, IntegrityCheckLevel checkLevel, string titleFilePath)
        {
            if (!System.IO.Path.Exists(titleFilePath))
            {
                Logger.Error?.Print(LogClass.Application, $"File \"{titleFilePath}\" does not exist.");
                return string.Empty;
            }

            using FileStream file = new(titleFilePath, FileMode.Open, FileAccess.Read);

            Nca mainNca = null;
            Nca patchNca = null;

            string extension = System.IO.Path.GetExtension(titleFilePath).ToLower();

            if (extension is ".nsp" or ".xci")
            {
                IFileSystem pfs;

                if (extension == ".xci")
                {
                    Xci xci = new(virtualFileSystem.KeySet, file.AsStorage());

                    pfs = xci.OpenPartition(XciPartitionType.Secure);
                }
                else
                {
                    PartitionFileSystem pfsTemp = new();
                    pfsTemp.Initialize(file.AsStorage()).ThrowIfFailure();
                    pfs = pfsTemp;
                }

                foreach (DirectoryEntryEx fileEntry in pfs.EnumerateEntries("/", "*.nca"))
                {
                    using UniqueRef<IFile> ncaFile = new();

                    pfs.OpenFile(ref ncaFile.Ref, fileEntry.FullPath.ToU8Span(), OpenMode.Read).ThrowIfFailure();

                    Nca nca = new(virtualFileSystem.KeySet, ncaFile.Get.AsStorage());

                    if (nca.Header.ContentType != NcaContentType.Program)
                    {
                        continue;
                    }

                    int dataIndex = Nca.GetSectionIndexFromType(NcaSectionType.Data, NcaContentType.Program);

                    if (nca.Header.GetFsHeader(dataIndex).IsPatchSection())
                    {
                        patchNca = nca;
                    }
                    else
                    {
                        mainNca = nca;
                    }
                }
            }
            else if (extension == ".nca")
            {
                mainNca = new Nca(virtualFileSystem.KeySet, file.AsStorage());
            }

            if (mainNca == null)
            {
                Logger.Error?.Print(LogClass.Application, "Extraction failure. The main NCA was not present in the selected file");

                return string.Empty;
            }

            (Nca updatePatchNca, _) = mainNca.GetUpdateData(virtualFileSystem, checkLevel, 0, out string _);

            if (updatePatchNca != null)
            {
                patchNca = updatePatchNca;
            }

            IFileSystem codeFs = null;

            if (patchNca == null)
            {
                if (mainNca.CanOpenSection(NcaSectionType.Code))
                {
                    codeFs = mainNca.OpenFileSystem(NcaSectionType.Code, IntegrityCheckLevel.ErrorOnInvalid);
                }
            }
            else
            {
                if (patchNca.CanOpenSection(NcaSectionType.Code))
                {
                    codeFs = mainNca.OpenFileSystemWithPatch(patchNca, NcaSectionType.Code, IntegrityCheckLevel.ErrorOnInvalid);
                }
            }

            if (codeFs == null)
            {
                Logger.Error?.Print(LogClass.Loader, "No ExeFS found in NCA");

                return string.Empty;
            }

            const string MainExeFs = "main";

            if (!codeFs.FileExists($"/{MainExeFs}"))
            {
                Logger.Error?.Print(LogClass.Loader, "No main binary ExeFS found in ExeFS");

                return string.Empty;
            }

            using UniqueRef<IFile> nsoFile = new();

            codeFs.OpenFile(ref nsoFile.Ref, $"/{MainExeFs}".ToU8Span(), OpenMode.Read).ThrowIfFailure();

            NsoReader reader = new();
            reader.Initialize(nsoFile.Release().AsStorage().AsFile(OpenMode.Read)).ThrowIfFailure();

            return Convert.ToHexString(reader.Header.ModuleId).ToUpperInvariant();
        }

        // [OpenPak] Games with private-online support vian OpenPak.
        [JsonIgnore]
        public bool IsOpenPakCompatible => !string.IsNullOrEmpty(OpenPakCompatibleVersion);

        // The single game version OpenPak currently supports for this title: the
        // installed version must be exactly this one, neither older nor newer (see IsOpenPakVersionOk).
        [JsonIgnore]
        public string OpenPakCompatibleVersion => OpenPakVersionFor(IdBaseString);

        // Same table, reachable without an ApplicationData (the compatibility list uses it).
        public static string OpenPakVersionFor(string idBase) => idBase switch
        {
            //
            // [OpenPak 2026-10-18] Online play requires 4.0.1 (MK8 server: OPENPAK_VERSION_MIN=4.0.1).
            "0100152000022000" => "4.0.1",  // Mario Kart 8 Deluxe
            "01006a800016e000" => "13.0.5", // Super Smash Bros. Ultimate
            "0100f8f0000a2000" => "5.5.2",  // Splatoon 2 (EU)
            "01003bc0000a0000" => "5.5.2",  // Splatoon 2 (US)
            "01003c700009c000" => "5.5.2",  // Splatoon 2 (JP)
            "01003c700009c800" => "5.5.2",  // Splatoon 2 (JP legacy alias)
            "01006f8002326000" => "3.0.3",  // Animal Crossing: New Horizons
            "0100dca0064a6000" => "1.4.0",  // Luigi's Mansion 3
            "0100c2500fc20000" => "12.0.1", // Splatoon 3
            "01008f6008c5e000" => "4.0.0",
            "0100a3d008c5c000" => "4.0.0",
            "010028600ebda000" => "1.2.2",  // Super Mario 3D World + Bowser's Fury
            "0100f43008c44000" => "2.0.2",
            "0100abf008968000" => "1.3.2",
            "01008db008c2c000" => "1.3.2",
            "010015100b514000" => "1.2.1",  // Super Mario Bros. Wonder
            "01006bd001e06000" => "1.0.17", // Minecraft: Nintendo Switch Edition
            "01009b500007c000" => "5.5.1",  // ARMS
            "0100bde00862a000" => "3.1.1",  // Mario Tennis Aces
            "0100c9c00e25c000" => "4.0.0",  // Mario Golf: Super Rush
            // [OpenPak 2026-09-20] Crash Team Racing Nitro-Fueled runs on Demonware, not NEX.
            // The built-in patches are keyed to build 1C689518406930512C13DDF4217E7676, which is
            // specific to this exact version; another update would not receive them.
            "0100f9f00c696000" => "1.0.15", // Crash Team Racing Nitro-Fueled
            "0100277011f1a000" => "1.0.2",  // Super Mario Bros. 35
            "0100ad9012510000" => "1.1.0", // Pac-Man 99 (the version the OpenPak servers serve)
            "01009b90006dc000" => "3.0.3",  // Super Mario Maker 2
            "0100000000010000" => "1.4.1",  // Super Mario Odyssey
            "010001701248c000" => "1.0.4",  // Super Monkey Ball Banana Mania
            "0100b6e012ebe000" => "1.1.17", // UNO
            "0100abd01785c000" => "1.0.3",  // Portal 2 (update v196608, NACP display version)
            _ => "",
        };

        // CTGP Deluxe mod. CTGPDX ships a Skyline plugin at romfs/skyline/plugins/CTGPDX.nro;
        // we hash it against the known-good CTGPDX v1.1.1 so a player can't join CTGPDX online
        // with tampered/fake tracks. A 3.0.3 install WITHOUT valid CTGPDX is blocked from online.
        private const string Mk8dxBaseId = "0100152000022000";
        private const string CtgpdxVersion = "3.0.3";
        private const string CtgpdxNroSha256 = "66771c3c609330649e95c30226528880e060ad649eadaf37db0356044d351345";

        private bool? _ctgpdxInstalled;

        [JsonIgnore]
        public bool IsCtgpdxInstalled
        {
            get
            {
                _ctgpdxInstalled ??= CheckCtgpdxMod();
                return _ctgpdxInstalled.Value;
            }
        }

        private bool CheckCtgpdxMod()
        {
            if (IdBaseString != Mk8dxBaseId)
            {
                return false;
            }

            try
            {
                foreach (string basePath in new[] { Ryujinx.HLE.HOS.ModLoader.GetModsBasePath(), Ryujinx.HLE.HOS.ModLoader.GetSdModsBasePath() })
                {
                    string dir = System.IO.Path.Combine(basePath, "contents", IdBaseString);
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    foreach (string nro in Directory.EnumerateFiles(dir, "CTGPDX.nro", SearchOption.AllDirectories))
                    {
                        if (!nro.Replace('\\', '/').EndsWith("romfs/skyline/plugins/CTGPDX.nro", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        using FileStream fs = File.OpenRead(nro);
                        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
                        if (hash.Equals(CtgpdxNroSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // Unreadable mods dir -> treat as not installed (fail closed on the CTGPDX variant).
            }

            return false;
        }

        // True when THIS install is the CTGPDX variant: MK8DX base 3.0.3 + a verified CTGPDX mod.
        [JsonIgnore]
        public bool IsCtgpdxVariant => IdBaseString == Mk8dxBaseId && Version == CtgpdxVersion && IsCtgpdxInstalled;

        // Reaches OpenPak online when the installed version is exactly the vanilla compatible
        // version, OR the CTGPDX variant (MK8DX 3.0.3 + verified CTGPDX).
        //
        // Each title has ONE supported version because the NEX access key and the protocol shape
        // are version-specific: a mismatched build doesn't play badly, it fails to talk to the
        // the lobby. Gating it here turns a confusing mid-match failure into a clear "wrong
        // version" applet before launch.
        //
        // This was temporarily bypassed to test vanilla MK8DX 3.0.3 online against the CTGPDX
        // crash; the test is over, so it is enforced again.
        [JsonIgnore]
        public bool IsOpenPakVersionOk =>
            // [OpenPak] DEV / unstamped local builds skip the exact-version gate so ANY version
            // of a compatible title can be tested online; stamped releases keep the strict check.
            //
            // ("4.0.1" == "4.0.1.0").
            IsOpenPakCompatible && (Ryujinx.Common.OpenPakGameVersion.IsExactly(Version, OpenPakCompatibleVersion)
                || IsCtgpdxVariant || !Ryujinx.Common.ReleaseInformation.IsValid);

        // Splatoon 2 uses schedule byaml; Scarlet and Violet use event BCAT and Legends: Z-A
        // and Sword/Shield use it for OpenPak's Mystery Gifts. Switch Sports refuses online without its
        // Root00 data tables.
        // Super Smash Bros. Ultimate reads its main menu news ticker (line_news) from it;
        // without it the ticker says "Connect to the Internet".
        // Only these titles should show the BCAT download action.
        [JsonIgnore]
        public bool RequiresOpenPakByaml => IdBaseString switch
        {
            "0100f8f0000a2000" or "01003bc0000a0000" or "01003c700009c000" or "01003c700009c800" or
            "0100c2500fc20000" or "01008f6008c5e000" or "0100a3d008c5c000" or "0100f43008c44000" or
            "0100d2f00d5c0000" or "0100abf008968000" or "01008db008c2c000" or "01006a800016e000" => true,
            _ => false,
        };

        [JsonIgnore]
        public string OpenPakTooltip =>
            IsCtgpdxVariant
                ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_TooltipCtgpdx]
                : LocaleManager.Instance.UpdateAndGetDynamicValue(
                    LocaleKeys.Dialog_OpenPak_TooltipVersionFormat, OpenPakCompatibleVersion);

        // Dormant: the public OpenPak catalogue does not return version requirements.
        // Keep the version badge and its template so it can be enabled if that API gains versions.
        [JsonIgnore]
        public bool ShowOpenPakVersionBadge => false;

        // Badge label shown in the game list (version made visible, not just on hover).
        [JsonIgnore]
        public string OpenPakBadge =>
            IsCtgpdxVariant
                ? "OpenPak · CTGPDX · 3.0.3"
                : $"OpenPak · v{OpenPakCompatibleVersion}";
    }
}
