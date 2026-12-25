using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Gommon;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Ava.Utilities;
using Ryujinx.Common;
using Ryujinx.Common.Helper;
using Ryujinx.Common.Logging;
using SharpCompress.Archives;
using SharpCompress.Compressors.Xz;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Systems
{
    internal static partial class Updater
    {
        private static readonly string _homeDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string _updateDir = Path.Combine(Path.GetTempPath(), "Ryujinx", "update");
        private static readonly string _updateExtractDir = Path.Combine(_updateDir, "extracted");
        private static readonly string _updatePublishDir = Path.Combine(_updateExtractDir, "publish");

        private static string _expectedUpdateSha256;
        private static bool _updateSuccessful;
        private static bool _running;

        public static async Task BeginUpdateAsync(bool showVersionUpToDate = false)
        {
            if (_running)
            {
                return;
            }

            _running = true;

            Optional<(Version, Version)> versionTuple = await CheckVersionAsync(showVersionUpToDate);

            if (_running is false || !versionTuple.HasValue)
                return;

            (Version currentVersion, Version newVersion) = versionTuple.Value;

            if (newVersion <= currentVersion)
            {
                if (showVersionUpToDate)
                {
                    await ContentDialogHelper.CreateUpdaterUpToDateInfoDialog(
                        LocaleManager.Instance[LocaleKeys.DialogUpdaterAlreadyOnLatestVersionMessage],
                        string.Empty,
                        changelogUrl: _versionResponse.ReleaseUrlFormat.Format(currentVersion));
                }

                Logger.Info?.Print(LogClass.Application, "Up to date.");

                _running = false;

                return;
            }

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                string newVersionString = ReleaseInformation.IsCanaryBuild
                    ? $"Canary {currentVersion}  Canary {newVersion}"
                    : $"{currentVersion}  {newVersion}";

                Logger.Info?.Print(LogClass.Application, $"Version found: {newVersionString.Replace("", "->")}");

                UserResult shouldUpdate = await ContentDialogHelper.CreateUpdaterChoiceDialog(
                    LocaleManager.Instance[LocaleKeys.RyujinxUpdater],
                    LocaleManager.Instance[LocaleKeys.RyujinxUpdaterMessage],
                    newVersionString,
                    ReleaseInformation.GetChangelogUrl(currentVersion, newVersion));

                switch (shouldUpdate)
                {
                    case UserResult.Yes:
                        await UpdateRyujinx(_versionResponse.ArtifactUrl);
                        break;
                    default:
                        _running = false;
                        break;
                }
            });
        }

        private static HttpClient ConstructHttpClient()
        {
            HttpClient result = new();

            result.DefaultRequestHeaders.Add("User-Agent", $"Ryujinx-Updater/{ReleaseInformation.Version}");

            return result;
        }

        private static async Task UpdateRyujinx(string downloadUrl, string expectedSha256 = null)
        {
            _updateSuccessful = false;
            _expectedUpdateSha256 = expectedSha256;

            if (Directory.Exists(_updateDir))
            {
                Directory.Delete(_updateDir, true);
            }

            Directory.CreateDirectory(_updateDir);

            if (!OpenPakIsOwnReleaseUrl(downloadUrl))
            {
                downloadUrl = downloadUrl.Replace(".zip", ".7z");
                downloadUrl = downloadUrl.Replace(".tar.gz", ".tar.xz");
            }

            _archiveKind = OpenPakArchiveKindFromUrl(downloadUrl);

            string updateFile = _archiveKind == ArchiveKind.AppImage
                ? _appImagePath + ".update"
                : Path.Combine(_updateDir, "update.bin");

            FATaskDialog taskDialog = new()
            {
                Header = LocaleManager.Instance[LocaleKeys.RyujinxUpdater],
                SubHeader = LocaleManager.Instance[LocaleKeys.UpdaterDownloading],
                IconSource = new FASymbolIconSource { Symbol = FASymbol.Download },
                ShowProgressBar = true,
                XamlRoot = RyujinxApp.MainWindow,
            };

            Exception downloadError = null;

            taskDialog.Opened += async (_, _) =>
            {
                try
                {
                    await DownloadUpdateAsync(taskDialog, downloadUrl, updateFile);

                    if (_archiveKind == ArchiveKind.AppImage && OperatingSystem.IsLinux())
                    {
                        InstallAppImage(taskDialog, updateFile);
                    }
                    else
                    {
                        InstallUpdate(taskDialog, updateFile);
                    }
                }
                catch (Exception ex)
                {
                    downloadError = ex;

                    if (_archiveKind == ArchiveKind.AppImage)
                    {
                        TryDeleteFile(updateFile);
                    }

                    Logger.Warning?.Print(LogClass.Application, $"Update failed: {ex.Message}");
                    await Dispatcher.UIThread.InvokeAsync(() => taskDialog.Hide());
                }
            };

            await taskDialog.ShowAsync(true);

            if (downloadError != null)
            {
                ExceptionDispatchInfo.Capture(downloadError).Throw();
            }

            if (!_updateSuccessful)
            {
                return;
            }

            bool shouldRestart = true;

            if (!OperatingSystem.IsMacOS() && !_openpakHomeMenuRestart)
            {
                shouldRestart = await ContentDialogHelper.CreateChoiceDialog(LocaleManager.Instance[LocaleKeys.RyujinxUpdater],
                    LocaleManager.Instance[LocaleKeys.DialogUpdaterCompleteMessage],
                    LocaleManager.Instance[LocaleKeys.DialogUpdaterRestartMessage]);
            }

            if (!shouldRestart)
            {
                return;
            }

            List<string> arguments = CommandLineState.Arguments.ToList();

            if (_openpakHomeMenuRestart && !arguments.Contains("@home-menu"))
            {
                arguments.Add("@home-menu");
            }

            string executableDirectory = AppDomain.CurrentDomain.BaseDirectory;

            if (OperatingSystem.IsMacOS())
            {
                string baseBundlePath = Path.GetFullPath(Path.Combine(executableDirectory, "..", ".."));
                string newBundlePath = Path.Combine(_updateExtractDir, "Ryujinx.app");
                string updaterScriptPath = Path.Combine(newBundlePath, "Contents", "Resources", "updater.sh");
                string currentPid = Environment.ProcessId.ToString();

                arguments.InsertRange(0, new List<string> { updaterScriptPath, baseBundlePath, newBundlePath, currentPid });
                Process.Start("/bin/bash", arguments);
            }
            else if (_appImagePath is not null)
            {
                RestartAppImage(arguments);
            }
            else
            {
                string ryuName = Path.GetFileName(Environment.ProcessPath) ?? string.Empty;

                if (ryuName.EndsWith(".ryuold"))
                {
                    ryuName = ryuName[..^7];
                }

                if (ryuName.Length == 0 || !Path.Exists(Path.Combine(executableDirectory, ryuName)))
                {
                    ryuName = OperatingSystem.IsWindows() ? "Ryujinx.exe" : "Ryujinx";
                }

                bool relaunched = false;

                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        string quotedArgs = string.Join(' ',
                            arguments.Select(a => $"\"{a}\""));

                        ProcessStartInfo delayedStart = new("cmd.exe")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WorkingDirectory = executableDirectory,
                        };

                        delayedStart.Arguments =
                            $"/s /c \"ping 127.0.0.1 -n 3 > nul & start \"\" \"{ryuName}\" {quotedArgs}\"";

                        Process.Start(delayedStart);
                        relaunched = true;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning?.Print(LogClass.Application,
                            $"[OpenPak] Delayed relaunch failed ({ex.Message}); starting directly.");
                    }
                }

                if (!relaunched)
                {
                    ProcessStartInfo processStart = new(ryuName)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = executableDirectory,
                    };

                    foreach (string argument in arguments)
                    {
                        processStart.ArgumentList.Add(argument);
                    }

                    Process.Start(processStart);
                }
            }

            Environment.Exit(0);
        }

        private static async Task DownloadUpdateAsync(FATaskDialog taskDialog, string downloadUrl, string updateFile)
        {
            using HttpClient client = ConstructHttpClient();
            client.Timeout = TimeSpan.FromDays(1);

            using HttpResponseMessage response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            long writtenBytes = 0;
            int lastPercent = -1;

            await using Stream remoteStream = await response.Content.ReadAsStreamAsync();
            await using FileStream localStream = new(updateFile, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            byte[] buffer = new byte[128 * 1024];
            int read;

            while ((read = await remoteStream.ReadAsync(buffer)) > 0)
            {
                await localStream.WriteAsync(buffer.AsMemory(0, read));
                hash.AppendData(buffer, 0, read);
                writtenBytes += read;

                if (totalBytes > 0)
                {
                    int percent = (int)Math.Min(100, writtenBytes * 100 / totalBytes);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            taskDialog.SetProgressBarState(percent, FATaskDialogProgressState.Normal);
                            RyujinxApp.SetTaskbarProgressValue(writtenBytes, totalBytes);
                        });
                    }
                }
            }

            string actualSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

            if (!string.IsNullOrEmpty(_expectedUpdateSha256) &&
                !actualSha256.Equals(_expectedUpdateSha256, StringComparison.OrdinalIgnoreCase))
            {
                await localStream.DisposeAsync();
                TryDeleteFile(updateFile);
                throw new InvalidDataException("Downloaded update failed its SHA-256 checksum check.");
            }

            if (OperatingSystem.IsMacOS())
            {
                using Process xattrProcess = Process.Start("xattr",
                    ["-d", "com.apple.quarantine", updateFile]);
                xattrProcess.WaitForExit();
            }
        }

        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        private static void ExtractTarGzipFile(string archivePath, string outputDirectoryPath)
        {
            using FileStream inStream = File.OpenRead(archivePath);
            using GZipStream gzipStream = new(inStream, CompressionMode.Decompress);

            TarFile.ExtractToDirectory(gzipStream, outputDirectoryPath, true);
        }

        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        private static void ExtractTarXzipFile(string archivePath, string outputDirectoryPath)
        {
            using FileStream inStream = File.OpenRead(archivePath);
            using XZStream gzipStream = new(inStream);

            TarFile.ExtractToDirectory(gzipStream, outputDirectoryPath, true);
        }

        private static void ExtractZipFile(string archivePath, string outputDirectoryPath)
        {
            ZipFile.ExtractToDirectory(archivePath, outputDirectoryPath);
        }

        private static void Extract7ZipFile(string archivePath, string outputDirectoryPath)
        {
            using IArchive archive = ArchiveFactory.OpenArchive(archivePath);
            archive.WriteToDirectory(outputDirectoryPath);
        }

        private static string GetUpdatePayloadRoot()
        {
            return Directory.Exists(_updatePublishDir) ? _updatePublishDir : _updateExtractDir;
        }

        private static void TryDeleteFile(string path)
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return;
                    }

                    File.Delete(path);
                    return;
                }
                catch (IOException) when (attempt < 7)
                {
                    System.Threading.Thread.Sleep(150 * (attempt + 1));
                }
                catch (UnauthorizedAccessException) when (attempt < 7)
                {
                    System.Threading.Thread.Sleep(150 * (attempt + 1));
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Could not delete temporary update file: {ex.Message}");
                    return;
                }
            }

            Logger.Warning?.Print(LogClass.Application, $"[OpenPak] Could not delete temporary update file: {path}");
        }

        private static void InstallUpdate(FATaskDialog taskDialog, string updateFile)
        {
            taskDialog.SubHeader = LocaleManager.Instance[LocaleKeys.UpdaterExtracting];
            taskDialog.SetProgressBarState(0, FATaskDialogProgressState.Normal);

            if (Directory.Exists(_updateExtractDir))
            {
                Directory.Delete(_updateExtractDir, true);
            }

            Directory.CreateDirectory(_updateExtractDir);

            switch (_archiveKind)
            {
                case ArchiveKind.Zip:
                    ExtractZipFile(updateFile, _updateExtractDir);
                    break;
                case ArchiveKind.SevenZip:
                    Extract7ZipFile(updateFile, _updateExtractDir);
                    break;
                case ArchiveKind.TarGz:
                    ExtractTarGzipFile(updateFile, _updateExtractDir);
                    break;
                case ArchiveKind.TarXz when OperatingSystem.IsLinux() || OperatingSystem.IsMacOS():
                    ExtractTarXzipFile(updateFile, _updateExtractDir);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported update archive: {_archiveKind}");
            }

            taskDialog.SetProgressBarState(100, FATaskDialogProgressState.Normal);
            TryDeleteFile(updateFile);

            string payloadRoot = GetUpdatePayloadRoot();

            if (!Directory.Exists(payloadRoot) || !Directory.EnumerateFileSystemEntries(payloadRoot).Any())
            {
                throw new InvalidDataException("Update archive contains no files.");
            }

            if (OperatingSystem.IsMacOS())
            {
                _updateSuccessful = true;
                taskDialog.Hide();
                return;
            }

            List<string> allFiles = EnumerateFilesToDelete(payloadRoot).ToList();
            List<(string Original, string Backup)> backups = [];

            taskDialog.SubHeader = LocaleManager.Instance[LocaleKeys.UpdaterRenaming];
            taskDialog.SetProgressBarState(0, FATaskDialogProgressState.Normal);

            try
            {
                int index = 0;

                foreach (string file in allFiles)
                {
                    index++;
                    string backup = file + ".ryuold";

                    try
                    {
                        if (File.Exists(backup))
                        {
                            File.Delete(backup);
                        }

                        File.Move(file, backup);
                        backups.Add((file, backup));
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning?.Print(LogClass.Application,
                            LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.UpdaterRenameFailed, file));
                        Logger.Debug?.Print(LogClass.Application, ex.Message);
                    }

                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        taskDialog.SetProgressBarState(GetPercentage(index, allFiles.Count), FATaskDialogProgressState.Normal);
                    });
                }

                taskDialog.SubHeader = LocaleManager.Instance[LocaleKeys.UpdaterAddingFiles];
                taskDialog.SetProgressBarState(0, FATaskDialogProgressState.Normal);

                MoveAllFilesOver(payloadRoot, _homeDir, taskDialog);
                EnsureUnixExecutables();
            }
            catch
            {
                RollbackBackups(backups);
                throw;
            }

            try
            {
                Directory.Delete(_updateDir, true);
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"Could not remove update temp folder: {ex.Message}");
            }

            _updateSuccessful = true;
            taskDialog.Hide();
        }

        private static void RollbackBackups(List<(string Original, string Backup)> backups)
        {
            foreach ((string original, string backup) in backups)
            {
                try
                {
                    if (File.Exists(original))
                    {
                        File.Delete(original);
                    }

                    if (File.Exists(backup))
                    {
                        File.Move(backup, original);
                    }
                }
                catch
                {
                }
            }
        }

        private static void EnsureUnixExecutables()
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                return;
            }

            foreach (string name in new[] { "Ryujinx", "Ryujinx.sh" })
            {
                string path = Path.Combine(_homeDir, name);

                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    UnixFileMode mode = File.GetUnixFileMode(path);
                    File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.Application, $"Could not mark {name} executable: {ex.Message}");
                }
            }
        }

        public static bool CanUpdate(bool showWarnings = false)
        {
#if !DISABLE_UPDATER
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                if (showWarnings)
                {
                    Dispatcher.UIThread.InvokeAsync(() =>
                        ContentDialogHelper.CreateWarningDialog(
                            LocaleManager.Instance[LocaleKeys.DialogUpdaterNoInternetMessage],
                            LocaleManager.Instance[LocaleKeys.DialogUpdaterNoInternetSubMessage])
                    );
                }

                return false;
            }

            if (Program.Version.Contains("dirty") || !ReleaseInformation.IsValid || RunningPlatform.IsIntelMac)
            {
                if (showWarnings)
                {
                    Dispatcher.UIThread.InvokeAsync(() =>
                        ContentDialogHelper.CreateWarningDialog(
                            LocaleManager.Instance[LocaleKeys.DialogUpdaterDirtyBuildMessage],
                            LocaleManager.Instance[LocaleKeys.DialogUpdaterDirtyBuildSubMessage])
                    );
                }

                return false;
            }

            return true;
#else
            if (showWarnings)
            {
                Dispatcher.UIThread.InvokeAsync(() =>
                    ContentDialogHelper.CreateWarningDialog(
                        LocaleManager.Instance[LocaleKeys.UpdaterDisabledWarningTitle],
                        LocaleManager.Instance[LocaleKeys.DialogUpdaterDirtyBuildSubMessage])
                );
            }

            return false;
#endif
        }

        private static IEnumerable<string> EnumerateFilesToDelete(string payloadRoot)
        {
            IEnumerable<string> files = Directory.EnumerateFiles(_homeDir);

            if (_running)
            {
                IEnumerable<string> oldFiles = Directory.EnumerateFiles(_homeDir, "*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName);
                IEnumerable<string> newFiles = Directory.EnumerateFiles(payloadRoot, "*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName);
                IEnumerable<string> userFiles = oldFiles.Except(newFiles).Select(filename => Path.Combine(_homeDir, filename));

                files = files.Except(userFiles);
            }

            return files
                .Where(f => !f.EndsWith(".ryuold", StringComparison.OrdinalIgnoreCase))
                .Where(f => !new FileInfo(f).Attributes.HasFlag(FileAttributes.Hidden | FileAttributes.System));
        }

        private static void MoveAllFilesOver(string root, string dest, FATaskDialog taskDialog)
        {
            int total = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
            int moved = 0;

            foreach (string directory in Directory.GetDirectories(root))
            {
                string dirName = Path.GetFileName(directory);

                if (dirName.Equals(OpenPakPortableDirName, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(Path.Combine(dest, dirName));

                    Logger.Info?.Print(LogClass.Application,
                        "[OpenPak] Preserving the existing 'portable' folder; the update will not write into it.");

                    continue;
                }

                if (!Directory.Exists(Path.Combine(dest, dirName)))
                {
                    Directory.CreateDirectory(Path.Combine(dest, dirName));
                }

                MoveAllFilesOver(directory, Path.Combine(dest, dirName), taskDialog);
            }

            foreach (string file in Directory.GetFiles(root))
            {
                moved++;
                File.Move(file, Path.Combine(dest, Path.GetFileName(file)), true);

                int current = moved;
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    taskDialog.SetProgressBarState(GetPercentage(current, total), FATaskDialogProgressState.Normal);
                });
            }
        }

        public static void CleanupUpdate()
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(_homeDir, "*.ryuold", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static double GetPercentage(double value, double max)
        {
            return max == 0 ? 0 : value / max * 100;
        }

        private static string BuildPlatformExtension()
        {
            if (RunningPlatform.IsMacOS)
                return "macos_universal.app.tar.gz";

#pragma warning disable CS8509
            string osPrefix = RunningPlatform.CurrentOS switch
            {
                OperatingSystemType.Linux => "linux",
                OperatingSystemType.Windows => "win"
            };

            string archSuffix = RunningPlatform.Architecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X64 => "x64",
                _ => throw new PlatformNotSupportedException($"Unknown architecture {Enum.GetName(RunningPlatform.Architecture)}."),
            };

            string fileExtension = RunningPlatform.CurrentOS switch
#pragma warning restore CS8509
            {
                OperatingSystemType.Linux => "tar.gz",
                OperatingSystemType.Windows => "zip"
            };

            return $"{osPrefix}_{archSuffix}.{fileExtension}";
        }
    }
}
