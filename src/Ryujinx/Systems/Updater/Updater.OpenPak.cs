using Avalonia.Threading;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Systems
{
    internal static partial class Updater
    {
        private const string OpenPakLatestReleaseApi =
            "https://api.github.com/repos/KKiiya/Ryujinx-OpenPak/releases/latest";

        private const string OpenPakReleasesApi =
            "https://api.github.com/repos/KKiiya/Ryujinx-OpenPak/releases?per_page=100";

        private const string OpenPakReleasesPage =
            "https://github.com/KKiiya/Ryujinx-OpenPak/releases";

        private const string OpenPakPortableDirName = "portable";
        private const string ChecksumsAssetName = "SHA256SUMS.txt";

        internal enum ArchiveKind
        {
            Unknown,
            Zip,
            SevenZip,
            TarGz,
            TarXz,
            AppImage,
        }

        private static ArchiveKind _archiveKind;

        private static readonly string[] _allowedAssetHosts =
        [
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
        ];

        private sealed record OpenPakBuildIdentity(
            OpenPakUpdateChannel Channel,
            Version Version,
            long NightlyDate,
            long NightlyRun,
            string DisplayVersion);

        private sealed record OpenPakRelease(
            OpenPakUpdateChannel Channel,
            Version Version,
            long NightlyDate,
            long NightlyRun,
            string Tag,
            string DisplayVersion,
            string AssetName,
            string AssetUrl,
            string Digest,
            string ChecksumUrl);

        private static bool OpenPakIsOwnReleaseUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            if (!_allowedAssetHosts.Any(host => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.StartsWith("/KKiiya/Ryujinx-OpenPak/", StringComparison.OrdinalIgnoreCase);
        }

        private static ArchiveKind OpenPakArchiveKindFromUrl(string url)
        {
            if (url is null)
            {
                return ArchiveKind.Unknown;
            }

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

            if (url.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
            {
                return ArchiveKind.AppImage;
            }

            return url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ArchiveKind.Zip : ArchiveKind.Unknown;
        }

        public static async Task BeginOpenPakUpdateAsync(bool showVersionUpToDate = false)
        {
            if (_running)
            {
                return;
            }

            _running = true;

            try
            {
                if (!TryGetInstalledIdentity(out OpenPakBuildIdentity current))
                {
                    Logger.Warning?.Print(LogClass.Application,
                        $"[OpenPak] Cannot parse the running version ('{Program.Version}'); skipping update check.");

                    return;
                }

                OpenPakRelease release = await QueryOpenPakReleaseAsync();

                if (release is null)
                {
                    if (showVersionUpToDate)
                    {
                        await ContentDialogHelper.CreateWarningDialog(
                            LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateCheckFailed],
                            LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateCheckFailedSub]);
                    }

                    return;
                }

                if (!IsReleaseNewer(release, current))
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

                if (string.IsNullOrEmpty(release.AssetUrl))
                {
                    Logger.Warning?.Print(LogClass.Application,
                        $"[OpenPak] Release {release.DisplayVersion} has no build for this platform.");

                    await ContentDialogHelper.CreateWarningDialog(
                        LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateNoAsset],
                        OpenPakReleasesPage);

                    return;
                }

                if (!OpenPakIsOwnReleaseUrl(release.AssetUrl))
                {
                    Logger.Error?.Print(LogClass.Application,
                        $"[OpenPak] Refusing update: asset url is not served by GitHub for this repo ({release.AssetUrl}).");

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
                        $"{current.DisplayVersion} -> {release.DisplayVersion}",
                        OpenPakReleasesPage);

                    accepted = choice == UserResult.Yes;
                });

                if (accepted)
                {
                    await DownloadAndInstallOpenPakReleaseAsync(release);
                }
            }
            catch (Exception ex)
            {
                Logger.Error?.Print(LogClass.Application, $"[OpenPak] Update check failed: {ex.Message}");
            }
            finally
            {
                if (!_updateSuccessful)
                {
                    _running = false;
                }
            }
        }

        private static bool _openpakHomeMenuRestart;
        private static OpenPakRelease _openpakHomeMenuRelease;

        public static void HookHomeMenuUpdate()
        {
            Ryujinx.Common.Configuration.OpenPakSystemUpdate.Check = async () =>
            {
                if (!TryGetInstalledIdentity(out OpenPakBuildIdentity current))
                {
                    Logger.Info?.Print(LogClass.Application, $"[OpenPak] HOME Menu update check: local build '{Program.Version}', not updated");

                    return null;
                }

                OpenPakRelease release = await QueryOpenPakReleaseAsync();

                if (release is null || !IsReleaseNewer(release, current) ||
                    string.IsNullOrEmpty(release.AssetUrl) || !OpenPakIsOwnReleaseUrl(release.AssetUrl))
                {
                    return null;
                }

                _openpakHomeMenuRelease = release;

                return release.DisplayVersion;
            };

            Ryujinx.Common.Configuration.OpenPakSystemUpdate.Install = () => Dispatcher.UIThread.Post(async () =>
            {
                if (_running || _openpakHomeMenuRelease == null)
                {
                    return;
                }

                _running = true;
                _openpakHomeMenuRestart = true;

                try
                {
                    await DownloadAndInstallOpenPakReleaseAsync(_openpakHomeMenuRelease);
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

        public static async Task<string> OpenPakNewerVersionAsync()
        {
            try
            {
                if (!TryGetInstalledIdentity(out OpenPakBuildIdentity current))
                {
                    return null;
                }

                OpenPakRelease release = await QueryOpenPakReleaseAsync();

                return release is not null && IsReleaseNewer(release, current) &&
                       !string.IsNullOrEmpty(release.AssetUrl)
                    ? release.DisplayVersion
                    : null;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<bool> OpenPakUpdateAvailableAsync()
        {
            try
            {
                if (!TryGetInstalledIdentity(out OpenPakBuildIdentity current))
                {
                    return false;
                }

                OpenPakRelease release = await QueryOpenPakReleaseAsync();

                return release is not null
                    && IsReleaseNewer(release, current)
                    && !string.IsNullOrEmpty(release.AssetUrl)
                    && OpenPakIsOwnReleaseUrl(release.AssetUrl);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetInstalledIdentity(out OpenPakBuildIdentity identity)
        {
            identity = null;

            string raw = Program.Version ?? string.Empty;

            if (ReleaseInformation.IsNightlyBuild)
            {
                int marker = raw.IndexOf("-nightly.", StringComparison.Ordinal);
                if (marker <= 0)
                {
                    return false;
                }

                string baseText = raw[..marker];
                string suffix = raw[(marker + "-nightly.".Length)..];
                string[] parts = suffix.Split('.');

                if (parts.Length < 2 ||
                    parts[0].Length != 8 ||
                    !Version.TryParse(baseText, out Version baseVersion) ||
                    !long.TryParse(parts[0], out long date) ||
                    !long.TryParse(parts[1], out long run))
                {
                    return false;
                }

                identity = new OpenPakBuildIdentity(OpenPakUpdateChannel.Nightly, baseVersion, date, run, raw);
                return true;
            }

            int suffixIndex = raw.IndexOfAny(['-', '+', ' ']);
            string core = suffixIndex >= 0 ? raw[..suffixIndex] : raw;
            int end = 0;
            while (end < core.Length && (char.IsDigit(core[end]) || core[end] == '.'))
            {
                end++;
            }

            core = core[..end].Trim('.');
            if (core.Length == 0 || !Version.TryParse(core, out Version stableVersion))
            {
                return false;
            }

            identity = new OpenPakBuildIdentity(OpenPakUpdateChannel.Stable, stableVersion, 0, 0, stableVersion.ToString());
            return true;
        }

        private static bool TryParseReleaseTag(
            string rawTag,
            bool prerelease,
            out OpenPakUpdateChannel channel,
            out Version version,
            out long nightlyDate,
            out long nightlyRun,
            out string displayVersion)
        {
            channel = OpenPakUpdateChannel.Stable;
            version = null;
            nightlyDate = 0;
            nightlyRun = 0;
            displayVersion = string.Empty;

            string tag = (rawTag ?? string.Empty).Trim();

            if (tag.StartsWith("nightly-", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = tag.Split('-');
                if (parts.Length != 4 ||
                    !Version.TryParse(parts[1], out version) ||
                    parts[2].Length != 8 ||
                    !long.TryParse(parts[2], out nightlyDate) ||
                    !long.TryParse(parts[3], out nightlyRun) ||
                    nightlyRun <= 0)
                {
                    return false;
                }

                channel = OpenPakUpdateChannel.Nightly;
                displayVersion = $"{version}-nightly.{parts[2]}.{parts[3]}";
                return true;
            }

            if (prerelease)
            {
                return false;
            }

            string stableTag = tag.TrimStart('v', 'V');
            if (!Version.TryParse(stableTag, out version))
            {
                return false;
            }

            channel = OpenPakUpdateChannel.Stable;
            displayVersion = version.ToString();
            return true;
        }

        private static bool IsReleaseNewer(OpenPakRelease release, OpenPakBuildIdentity current)
        {
            if (release is null || current is null)
            {
                return false;
            }

            if (release.Channel != current.Channel)
            {
                return true;
            }

            if (release.Channel == OpenPakUpdateChannel.Nightly)
            {
                if (release.Version != current.Version)
                {
                    return release.Version > current.Version;
                }

                if (release.NightlyDate != current.NightlyDate)
                {
                    return release.NightlyDate > current.NightlyDate;
                }

                return release.NightlyRun > current.NightlyRun;
            }

            return release.Version > current.Version;
        }

        private static bool IsNewerNightly(OpenPakRelease candidate, OpenPakRelease other)
        {
            if (other is null)
            {
                return true;
            }

            if (candidate.Version != other.Version)
            {
                return candidate.Version > other.Version;
            }

            if (candidate.NightlyDate != other.NightlyDate)
            {
                return candidate.NightlyDate > other.NightlyDate;
            }

            return candidate.NightlyRun > other.NightlyRun;
        }

        private static async Task<OpenPakRelease> QueryOpenPakReleaseAsync()
        {
            OpenPakUpdateChannel targetChannel = OpenPakUpdateSettings.EffectiveChannel;

            using HttpClient http = ConstructHttpClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            if (targetChannel == OpenPakUpdateChannel.Stable)
            {
                using HttpResponseMessage response = await http.GetAsync(OpenPakLatestReleaseApi);
                if (!response.IsSuccessStatusCode)
                {
                    Logger.Warning?.Print(LogClass.Application,
                        $"[OpenPak] stable release check returned {(int)response.StatusCode}.");

                    return null;
                }

                using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    OpenPakRelease latest = ReadStableRelease(doc.RootElement);
                    if (latest is not null)
                    {
                        return latest;
                    }
                }

                // The latest full release can be a utility release (e.g. build-deps) with no
                // version tag. Fall back to scanning the list for the highest stable version.
                return await QueryOpenPakStableListAsync(http);
            }

            using HttpResponseMessage nightlyResponse = await http.GetAsync(OpenPakReleasesApi);
            if (!nightlyResponse.IsSuccessStatusCode)
            {
                Logger.Warning?.Print(LogClass.Application,
                    $"[OpenPak] nightly release check returned {(int)nightlyResponse.StatusCode}.");

                return null;
            }

            using JsonDocument nightlyDoc = JsonDocument.Parse(await nightlyResponse.Content.ReadAsStringAsync());
            if (nightlyDoc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            OpenPakRelease newest = null;
            OpenPakRelease bestWithAsset = null;

            foreach (JsonElement release in nightlyDoc.RootElement.EnumerateArray())
            {
                if (release.TryGetProperty("draft", out JsonElement draft) && draft.GetBoolean())
                {
                    continue;
                }

                bool prerelease = release.TryGetProperty("prerelease", out JsonElement prereleaseElement) &&
                    prereleaseElement.ValueKind == JsonValueKind.True;

                if (!prerelease || !release.TryGetProperty("tag_name", out JsonElement tagElement))
                {
                    continue;
                }

                string tag = tagElement.GetString() ?? string.Empty;

                if (!TryParseReleaseTag(tag, prerelease, out OpenPakUpdateChannel channel, out Version version,
                    out long date, out long run, out string display) ||
                    channel != OpenPakUpdateChannel.Nightly)
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Skipping unparsable nightly release tag '{tag}'.");

                    continue;
                }

                OpenPakRelease candidate = ReadPlatformAsset(release, channel, version, date, run, tag, display);

                if (IsNewerNightly(candidate, newest))
                {
                    newest = candidate;
                }

                if (!string.IsNullOrEmpty(candidate.AssetUrl) && IsNewerNightly(candidate, bestWithAsset))
                {
                    bestWithAsset = candidate;
                }
            }

            return bestWithAsset ?? newest;
        }

        private static async Task<OpenPakRelease> QueryOpenPakStableListAsync(HttpClient http)
        {
            using HttpResponseMessage response = await http.GetAsync(OpenPakReleasesApi);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Warning?.Print(LogClass.Application,
                    $"[OpenPak] stable release list check returned {(int)response.StatusCode}.");

                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            OpenPakRelease newest = null;
            OpenPakRelease bestWithAsset = null;

            foreach (JsonElement release in doc.RootElement.EnumerateArray())
            {
                if (release.TryGetProperty("draft", out JsonElement draft) && draft.GetBoolean())
                {
                    continue;
                }

                bool prerelease = release.TryGetProperty("prerelease", out JsonElement prereleaseElement) &&
                    prereleaseElement.ValueKind == JsonValueKind.True;

                if (prerelease || !release.TryGetProperty("tag_name", out JsonElement tagElement))
                {
                    continue;
                }

                string tag = tagElement.GetString() ?? string.Empty;

                if (!TryParseReleaseTag(tag, false, out OpenPakUpdateChannel channel, out Version version,
                    out long date, out long run, out string display) ||
                    channel != OpenPakUpdateChannel.Stable)
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Skipping unparsable stable release tag '{tag}'.");

                    continue;
                }

                OpenPakRelease candidate = ReadPlatformAsset(release, channel, version, date, run, tag, display);

                if (newest is null || version > newest.Version)
                {
                    newest = candidate;
                }

                if (!string.IsNullOrEmpty(candidate.AssetUrl) &&
                    (bestWithAsset is null || version > bestWithAsset.Version))
                {
                    bestWithAsset = candidate;
                }
            }

            return bestWithAsset ?? newest;
        }

        private static OpenPakRelease ReadStableRelease(JsonElement release)
        {
            if (release.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            if (release.TryGetProperty("prerelease", out JsonElement prerelease) && prerelease.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            if (!release.TryGetProperty("tag_name", out JsonElement tagElement))
            {
                return null;
            }

            string tag = tagElement.GetString() ?? string.Empty;

            if (!TryParseReleaseTag(tag, false, out OpenPakUpdateChannel channel, out Version version,
                out long date, out long run, out string display) ||
                channel != OpenPakUpdateChannel.Stable)
            {
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] Skipping unparsable stable release tag '{tag}'.");

                return null;
            }

            return ReadPlatformAsset(release, channel, version, date, run, tag, display);
        }

        private static OpenPakRelease ReadPlatformAsset(
            JsonElement release,
            OpenPakUpdateChannel channel,
            Version version,
            long nightlyDate,
            long nightlyRun,
            string tag,
            string displayVersion)
        {
            if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            {
                return new OpenPakRelease(channel, version, nightlyDate, nightlyRun, tag, displayVersion, null, null, null, null);
            }

            string platform = OperatingSystem.IsWindows() ? "windows"
                : OperatingSystem.IsLinux() ? "linux"
                : "macos";

            string[] arches = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => ["arm64", "aarch64"],
                Architecture.X64 => ["x64", "amd64", "x86_64"],
                _ => [],
            };

            if (OperatingSystem.IsMacOS() && arches.Length > 0)
            {
                arches = [.. arches, "universal"];
            }

            string assetName = null;
            string assetUrl = null;
            string digest = null;
            string checksumUrl = null;
            int bestPreference = 0;

            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out JsonElement nameElement) ? nameElement.GetString() ?? "" : "";
                string url = asset.TryGetProperty("browser_download_url", out JsonElement urlElement) ? urlElement.GetString() : null;
                string assetDigest = asset.TryGetProperty("digest", out JsonElement digestElement) && digestElement.ValueKind == JsonValueKind.String
                    ? digestElement.GetString()
                    : null;

                if (name.Equals(ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    checksumUrl = url;
                    continue;
                }

                if (url is null || arches.Length == 0)
                {
                    continue;
                }

                ArchiveKind kind = OpenPakArchiveKindFromUrl(name);

                bool nameMatches = name.Contains(platform, StringComparison.OrdinalIgnoreCase) &&
                    arches.Any(arch => name.Contains(arch, StringComparison.OrdinalIgnoreCase)) &&
                    kind != ArchiveKind.Unknown &&
                    (kind == ArchiveKind.AppImage) == (_appImagePath is not null);

                if (nameMatches)
                {
                    int preference = OperatingSystem.IsWindows() && kind == ArchiveKind.Zip ? 2 : 1;

                    if (preference > bestPreference)
                    {
                        assetName = name;
                        assetUrl = url;
                        digest = assetDigest;
                        bestPreference = preference;
                    }
                }
            }

            return new OpenPakRelease(channel, version, nightlyDate, nightlyRun, tag, displayVersion, assetName, assetUrl, digest, checksumUrl);
        }

        private static async Task DownloadAndInstallOpenPakReleaseAsync(OpenPakRelease release)
        {
            string checksum = await ResolveChecksumAsync(release);

            if (string.IsNullOrEmpty(checksum))
            {
                await ShowUpdateWarningAsync(LocaleKeys.Dialog_OpenPak_UpdateChecksumFailed);

                return;
            }

            _expectedUpdateSha256 = checksum;

            try
            {
                await UpdateRyujinx(release.AssetUrl, checksum);
            }
            catch (InvalidDataException ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Update rejected: {ex.Message}");
                await ShowUpdateWarningAsync(LocaleKeys.Dialog_OpenPak_UpdateChecksumFailed);
            }
            catch (Exception ex)
            {
                Logger.Error?.Print(LogClass.Application, $"[OpenPak] Update failed: {ex.Message}");
                await ShowUpdateWarningAsync(LocaleKeys.Dialog_OpenPak_UpdateInstallFailed);
            }
        }

        private static async Task ShowUpdateWarningAsync(LocaleKeys message)
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
                await ContentDialogHelper.CreateWarningDialog(
                    LocaleManager.Instance[message],
                    OpenPakReleasesPage));
        }

        private static async Task<string> ResolveChecksumAsync(OpenPakRelease release)
        {
            if (!string.IsNullOrEmpty(release.Digest) &&
                release.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                string digestHash = release.Digest["sha256:".Length..].Trim().ToLowerInvariant();

                if (IsSha256(digestHash))
                {
                    return digestHash;
                }
            }

            if (string.IsNullOrEmpty(release.ChecksumUrl) || !OpenPakIsOwnReleaseUrl(release.ChecksumUrl))
            {
                return null;
            }

            try
            {
                using HttpClient http = ConstructHttpClient();
                http.Timeout = TimeSpan.FromSeconds(15);

                using HttpResponseMessage response = await http.GetAsync(release.ChecksumUrl);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                string contents = await response.Content.ReadAsStringAsync();

                foreach (string line in contents.Split('\n'))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    string[] parts = trimmed.Split((char[])null, 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 2)
                    {
                        continue;
                    }

                    string name = parts[1].Trim().TrimStart('*');
                    string hash = parts[0].Trim().ToLowerInvariant();

                    if (name.Equals(release.AssetName, StringComparison.OrdinalIgnoreCase) && IsSha256(hash))
                    {
                        return hash;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Checksum download failed: {ex.Message}");
            }

            return null;
        }

        private static bool IsSha256(string value)
        {
            return value is { Length: 64 } && value.All(Uri.IsHexDigit);
        }
    }
}
