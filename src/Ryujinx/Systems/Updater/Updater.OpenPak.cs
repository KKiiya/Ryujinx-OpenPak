using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Common;
using Ryujinx.Common.Logging;
using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Ryujinx.Ava.Systems
{
    /// <summary>
    /// [OpenPak] Where an update comes from.
    ///
    /// and is reused as-is. Only the source changes: Ryujinx-OpenPak releases live on the
    /// OpenPakNetwork GitHub, not on the Ryubing update server, so this part answers "is there a
    /// newer build, and what is its download url".
    /// </summary>
    internal static partial class Updater
    {
        // The release LIST, deliberately not /releases/latest: that endpoint silently skips
        // prereleases, and OpenPak ships builds marked EXPERIMENTAL. Using it would mean the
        // updater reports "up to date" forever while a newer build sits on the release page.
        private const string OpenPakReleasesApi =
            "https://api.github.com/repos/OpenPakNetwork/Ryujinx-OpenPak/releases?per_page=10";

        private const string OpenPakReleasesPage =
            "https://github.com/OpenPakNetwork/Ryujinx-OpenPak/releases";

        // Mirrors AppDataManager.DefaultPortableDir, which is private and in another assembly.
        // If that ever changes, this has to follow, or updates start writing over player data.
        private const string OpenPakPortableDirName = "portable";

        internal enum ArchiveKind
        {
            Unknown,
            Zip,
            SevenZip,
            TarGz,
            TarXz,
        }

        private static ArchiveKind _archiveKind;

        // Hosts allowed to serve an update. The updater replaces the running install with whatever
        // it downloads, so this is the trust boundary of the whole feature: everything downstream
        // assumes the bytes came from here.
        private static readonly string[] _allowedAssetHosts =
        [
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
        ];

        /// <summary>
        /// True when the url is an HTTPS url served by GitHub for our own repository.
        ///
        /// Parsed as a Uri and matched on the HOST, never as a substring of the whole url: a naive
        /// Contains("OpenPakNetwork/") also accepts https://evil.com/OpenPakNetwork/x.zip and
        /// https://github.com.attacker.net/OpenPakNetwork/x.zip.
        /// </summary>
        private static bool OpenPakIsOwnReleaseUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                return false;
            }

            // https only: an http asset url would be a silent downgrade on the one download whose
            // authenticity actually matters.
            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            if (!_allowedAssetHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            // github.com must additionally be OUR repository; the asset CDN hosts serve opaque
            // paths, so the host itself is all that can be checked there.
            return !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.StartsWith("/OpenPakNetwork/Ryujinx-OpenPak/", StringComparison.OrdinalIgnoreCase);
        }

        private static ArchiveKind OpenPakArchiveKindFromUrl(string url)
        {
            if (url is null)
            {
                return ArchiveKind.Unknown;
            }

            // .tar.gz / .tar.xz first: a plain extension check would read both as their last suffix.
            if (url.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                return ArchiveKind.TarGz;
            }

            if (url.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            {
                return ArchiveKind.TarXz;
            }

            if (url.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
            {
                return ArchiveKind.SevenZip;
            }

            return url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? ArchiveKind.Zip
                : ArchiveKind.Unknown;
        }

        /// <summary>
        /// Checks the OpenPak release page and, if a newer build exists, offers to install it over
        /// the current one. Replaces the old flow, which sent the player to a browser and exited.
        /// </summary>
        public static async Task BeginOpenPakUpdateAsync(bool showVersionUpToDate = false)
        {
            if (_running)
            {
                return;
            }

            _running = true;

            try
            {
                if (!Version.TryParse(Program.Version, out Version currentVersion))
                {
                    Logger.Warning?.Print(LogClass.Application,
                        $"[OpenPak] Cannot parse the running version ('{Program.Version}'); skipping update check.");

                    return;
                }

                (Version newVersion, string assetUrl) = await QueryOpenPakReleaseAsync();

                if (newVersion is null)
                {
                    if (showVersionUpToDate)
                    {
                        await ContentDialogHelper.CreateWarningDialog(
                            LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateCheckFailed],
                            LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateCheckFailedSub]);
                    }

                    return;
                }

                if (newVersion <= currentVersion)
                {
                    if (showVersionUpToDate)
                    {
                        await ContentDialogHelper.CreateUpdaterUpToDateInfoDialog(
                            LocaleManager.Instance[LocaleKeys.DialogUpdaterAlreadyOnLatestVersionMessage],
                            string.Empty,
                            OpenPakReleasesPage);
                    }

                    Logger.Info?.Print(LogClass.Application, "[OpenPak] Up to date.");

                    return;
                }

                // No asset for this platform: say so plainly and point at the page, rather than
                // pretending there is nothing new.
                if (string.IsNullOrEmpty(assetUrl))
                {
                    Logger.Warning?.Print(LogClass.Application,
                        $"[OpenPak] Release {newVersion} has no build for this platform.");

                    await ContentDialogHelper.CreateWarningDialog(
                        LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateNoAsset],
                        OpenPakReleasesPage);

                    return;
                }

                // The url arrives inside a JSON response. TLS to api.github.com authenticates that
                // response, but the updater is the one component that runs what it downloads, so it
                // does not take the url on faith: it must be an https GitHub url for our own repo.
                if (!OpenPakIsOwnReleaseUrl(assetUrl))
                {
                    Logger.Error?.Print(LogClass.Application,
                        $"[OpenPak] Refusing update: asset url is not served by GitHub for this repo ({assetUrl}).");

                    await ContentDialogHelper.CreateWarningDialog(
                        LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateUntrustedUrl],
                        OpenPakReleasesPage);

                    return;
                }

                bool accepted = false;

                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    UserResult choice = await ContentDialogHelper.CreateUpdaterChoiceDialog(
                        LocaleManager.Instance[LocaleKeys.RyujinxUpdater],
                        LocaleManager.Instance[LocaleKeys.RyujinxUpdaterMessage],
                        $"{currentVersion} → {newVersion}",
                        OpenPakReleasesPage);

                    accepted = choice == UserResult.Yes;
                });

                if (!accepted)
                {
                    return;
                }

                // Hands over to the upstream machinery: download, extract, replace in place,
                await UpdateRyujinx(assetUrl);

                return;
            }
            catch (Exception ex)
            {
                Logger.Error?.Print(LogClass.Application, $"[OpenPak] Update check failed: {ex.Message}");
            }
            finally
            {
                // UpdateRyujinx clears _running itself once it has taken over; every path that
                // returns before that has to release it or the updater never runs again.
                if (!_updateSuccessful)
                {
                    _running = false;
                }
            }
        }

        private static bool _openpakHomeMenuRestart;
        private static string _openpakHomeMenuAsset;

        /// <summary>
        /// [OpenPak, HOME Menu work] "System Update" of the HOME Menu: checks the releases, and
        /// installs the newer one without asking, then starts the HOME Menu again.
        /// </summary>
        public static void HookHomeMenuUpdate()
        {
            Ryujinx.Common.Configuration.OpenPakSystemUpdate.Check = async () =>
            {
                string running = Program.Version;

                if (!Version.TryParse(running, out Version currentVersion))
                {
                    Logger.Info?.Print(LogClass.Application, $"[OpenPak] HOME Menu update check: local build '{Program.Version}', not updated");

                    return null;
                }

                (Version newVersion, string assetUrl) = await QueryOpenPakReleaseAsync();

                if (newVersion is null || newVersion <= currentVersion || string.IsNullOrEmpty(assetUrl) || !OpenPakIsOwnReleaseUrl(assetUrl))
                {
                    return null;
                }

                _openpakHomeMenuAsset = assetUrl;

                return newVersion.ToString();
            };

            Ryujinx.Common.Configuration.OpenPakSystemUpdate.Install = () => Dispatcher.UIThread.Post(async () =>
            {
                if (_running || _openpakHomeMenuAsset == null)
                {
                    return;
                }

                _running = true;
                _openpakHomeMenuRestart = true;

                try
                {
                    await UpdateRyujinx(_openpakHomeMenuAsset);
                }
                catch (Exception ex)
                {
                    Logger.Error?.Print(LogClass.Application, $"[OpenPak] HOME Menu update failed: {ex.Message}");
                }
                finally
                {
                    if (!_updateSuccessful)
                    {
                        _running = false;
                        _openpakHomeMenuRestart = false;
                    }
                }
            });
        }

        /// <summary>
        /// [OpenPak] The version of a newer release this build can install, or null (silent:
        /// unreachable means none).
        /// </summary>
        public static async Task<string> OpenPakNewerVersionAsync()
        {
            try
            {
                string running = Program.Version;

                if (!Version.TryParse(running, out Version currentVersion))
                {
                    return null;
                }

                (Version newVersion, string assetUrl) = await QueryOpenPakReleaseAsync();

                return newVersion is not null && newVersion > currentVersion && !string.IsNullOrEmpty(assetUrl) ? newVersion.ToString() : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Silent check for the "update available" indicator: no dialogs, no download. Returns
        /// false on any failure, because a background check is not worth bothering anyone about.
        /// </summary>
        public static async Task<bool> OpenPakUpdateAvailableAsync()
        {
            try
            {
                if (!Version.TryParse(Program.Version, out Version currentVersion))
                {
                    return false;
                }

                (Version newVersion, string assetUrl) = await QueryOpenPakReleaseAsync();

                // Only flag an update the player could actually install from here.
                return newVersion is not null
                    && newVersion > currentVersion
                    && !string.IsNullOrEmpty(assetUrl);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// check that cannot reach the network is not an error worth interrupting anyone over.
        /// </summary>
        private static async Task<(Version Version, string AssetUrl)> QueryOpenPakReleaseAsync()
        {
            using HttpClient http = ConstructHttpClient();
            http.Timeout = TimeSpan.FromSeconds(10);

            // GitHub rejects requests without a User-Agent. ConstructHttpClient already sets one.
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            HttpResponseMessage response = await http.GetAsync(OpenPakReleasesApi);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Warning?.Print(LogClass.Application,
                    $"[OpenPak] Release check returned {(int)response.StatusCode}.");

                return (null, null);
            }

            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            JsonElement root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Array)
            {
                return (null, null);
            }

            Version best = null;
            string bestAsset = null;

            foreach (JsonElement release in root.EnumerateArray())
            {
                // might have write access, and pushing one to players would be a mistake.
                if (release.TryGetProperty("draft", out JsonElement draft) && draft.GetBoolean())
                {
                    continue;
                }

                if (!release.TryGetProperty("tag_name", out JsonElement tagElement))
                {
                    continue;
                }

                // Tags read like "v1.4.4" or "1.4.4"; Version.TryParse wants the bare number.
                string tag = (tagElement.GetString() ?? "").TrimStart('v', 'V');

                if (!Version.TryParse(tag, out Version version))
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Skipping unparsable release tag '{tag}'.");

                    continue;
                }

                // branch published later would win. Compare versions and let the highest one lead.
                if (best is not null && version <= best)
                {
                    continue;
                }

                best = version;
                bestAsset = FindPlatformAsset(release);
            }

            return (best, bestAsset);
        }

        /// <summary>Picks the asset built for the platform AND architecture we are running on.</summary>
        private static string FindPlatformAsset(JsonElement release)
        {
            if (!release.TryGetProperty("assets", out JsonElement assets)
                || assets.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string platform = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "macos";

            // Architecture matters as much as the OS. Matching the platform alone picks whichever
            // a coin flip, and the loser gets an install that cannot start.
            string[] arches = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => ["arm64", "aarch64"],
                Architecture.X64 => ["x64", "amd64", "x86_64"],
                _ => [],
            };

            // The macOS release is a single universal bundle (arm64 + x64 in one .app), published
            // as "...-macos_universal.tar.gz". Its name carries no architecture tag, so without
            // this a Mac never found its update and reported "no build for this platform".
            if (OperatingSystem.IsMacOS() && arches.Length > 0)
            {
                arches = [.. arches, "universal"];
            }

            if (arches.Length == 0)
            {
                Logger.Warning?.Print(LogClass.Application,
                    $"[OpenPak] No known asset naming for {RuntimeInformation.OSArchitecture}.");

                return null;
            }

            // Match the platform tag, the architecture, AND an archive we can actually extract, so
            // checksums, installers and symbol bundles in the same release cannot be picked.
            return assets.EnumerateArray()
                .Select(a => new
                {
                    Name = a.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "",
                    Url = a.TryGetProperty("browser_download_url", out JsonElement u) ? u.GetString() : null,
                })
                .Where(a => a.Url is not null)
                .Where(a => a.Name.Contains(platform, StringComparison.OrdinalIgnoreCase))
                .Where(a => arches.Any(arch => a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase)))
                .Where(a => OpenPakArchiveKindFromUrl(a.Name) != ArchiveKind.Unknown)
                .Select(a => a.Url)
                .FirstOrDefault();
        }
    }
}
