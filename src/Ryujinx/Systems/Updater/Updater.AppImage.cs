using FluentAvalonia.UI.Controls;
using Ryujinx.Ava.Common.Locale;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;

namespace Ryujinx.Ava.Systems
{
    internal static partial class Updater
    {
        // An AppImage runs from a read-only mount, so its files can't be replaced one by one:
        // the .AppImage file itself is replaced. Null when not running from an AppImage.
        private static readonly string _appImagePath = FindAppImagePath();

        private static string FindAppImagePath()
        {
            if (!OperatingSystem.IsLinux())
            {
                return null;
            }

            string appImage = Environment.GetEnvironmentVariable("APPIMAGE");
            string appDir = Environment.GetEnvironmentVariable("APPDIR");

            // Both variables are inherited by child processes. Without the folder check, a normal
            // install started from another program's AppImage would overwrite that program.
            if (string.IsNullOrEmpty(appImage) || string.IsNullOrEmpty(appDir) || !File.Exists(appImage) ||
                !AppDomain.CurrentDomain.BaseDirectory.StartsWith(appDir.TrimEnd('/') + "/", StringComparison.Ordinal))
            {
                return null;
            }

            return appImage;
        }

        [SupportedOSPlatform("linux")]
        private static void InstallAppImage(FATaskDialog taskDialog, string updateFile)
        {
            taskDialog.SubHeader = LocaleManager.Instance[LocaleKeys.UpdaterAddingFiles];

            File.SetUnixFileMode(updateFile, File.GetUnixFileMode(_appImagePath) | UnixFileMode.UserExecute);

            // Same folder, so this is a single rename. The running copy keeps the old file open.
            File.Move(updateFile, _appImagePath, true);

            _updateSuccessful = true;
            taskDialog.Hide();
        }

        private static void RestartAppImage(IEnumerable<string> arguments)
        {
            ProcessStartInfo start = new(_appImagePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_appImagePath),
            };

            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            Process.Start(start);
        }
    }
}
