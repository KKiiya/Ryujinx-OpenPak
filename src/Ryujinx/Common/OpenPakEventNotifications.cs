using Ryujinx.Ava.Common.Locale;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// [OpenPak] Notifications of the emulator, drawn like the console's: a controller gone or
    /// low on battery, a screenshot saved, a game added to the library, an OpenPak badge earned.
    /// </summary>
    public static class OpenPakEventNotifications
    {
        // The pictogram of a controller, from the name the system gives it (Assets/ControllerIcons).
        private static string PictogramOf(string name)
        {
            string n = name.ToLowerInvariant();

            if (n.Contains("xbox"))
            {
                return "controller_xbox";
            }

            if (n.Contains("dualsense") || n.Contains("ps5"))
            {
                return "controller_ps5";
            }

            if (n.Contains("dualshock") || n.Contains("ps4") || n.Contains("playstation"))
            {
                return "controller_ps4";
            }

            return "controller_pro";
        }

        /// <summary>The console running, if one is (set by the window).</summary>
        public static Func<Ryujinx.HLE.Switch> Console { get; set; }

        // The controller in use is another one: its picture in the HOME Menu, at once.
        private static void ControllerPicture(string name)
        {
            Ryujinx.HLE.HOS.Services.Sdb.Pl.ControllerStyle style = Ryujinx.HLE.HOS.Services.Sdb.Pl.ControllerButtonFont.StyleOf(name);

            Task.Run(() =>
            {
                try
                {
                    Ryujinx.HLE.HOS.OpenPakControllerPictures.Show(Console?.Invoke(), style);
                }
                catch (Exception e)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] controller picture left as it is: {e.Message}");
                }
            });
        }

        // A controller plugged in: the console's "Joy-Con attached" effect on the sides of the
        // screen, in the colour of the controller (green for an Xbox one, blue for a PlayStation
        // one, their own for Joy-Con, grey for the others).
        private const uint RailEffectTag = 0x178A;

        private static void ControllerPlugged(string name)
        {
            ControllerPicture(name);
            RailEffect(name, 0);
        }

        // The same on the way out: the console's "Joy-Con detached" effect, then the picture and
        // the symbols of a controller still there.
        private static void ControllerUnplugged(string name)
        {
            RailEffect(name, 1);
            ControllerPictureGone(name);
        }

        private static void RailEffect(string name, byte gone)
        {
            Ryujinx.Input.SDL3.JoyConColors colors = Ryujinx.Input.SDL3.JoyConColors.Of(name);

            if (OpenPakHomeMenuVanilla.Enabled || !Ryujinx.HLE.HOS.HomeMenuStatus.Running)
            {
                return;
            }

            string n = (name ?? "").ToLowerInvariant();
            bool left = n.Contains("joy-con (l)");
            bool right = n.Contains("joy-con (r)");

            uint color = Ryujinx.HLE.HOS.Services.Sdb.Pl.ControllerButtonFont.StyleOf(name) switch
            {
                Ryujinx.HLE.HOS.Services.Sdb.Pl.ControllerStyle.Xbox => 0x107C10,
                Ryujinx.HLE.HOS.Services.Sdb.Pl.ControllerStyle.PlayStation4 or Ryujinx.HLE.HOS.Services.Sdb.Pl.ControllerStyle.PlayStation5 => 0x0070D1,
                _ => left ? colors?.Body ?? 0x0AB9E6 : right ? colors?.Body ?? 0xFF3C28 : 0x828282,
            };

            for (int side = 0; side < 2; side++)
            {
                if ((side == 0 && right) || (side == 1 && left))
                {
                    continue;
                }

                // the colour (red, green, blue, opaque), then the side and the event (0: attached)
                byte[] data = new byte[0x48];

                data[0] = (byte)(color >> 16);
                data[1] = (byte)(color >> 8);
                data[2] = (byte)color;
                data[3] = 0xFF;
                data[0x38] = (byte)side;
                data[0x40] = gone;

                Ryujinx.Horizon.Ovln.OvlnNotifications.PostNow(RailEffectTag, data);
            }

            Logger.Info?.Print(LogClass.Application, $"[OpenPak] controller {(gone == 0 ? "plugged in" : "unplugged")} ({name}): effect in #{color:X6}");
        }

        // The one gone was the one shown: the one of a controller still there, or the console's.
        private static void ControllerPictureGone(string name)
        {
            string left = null;

            foreach (string other in Ryujinx.Input.SDL3.SDL3GamepadDriver.OpenPakControllerNames)
            {
                left ??= other;
            }

            ControllerPicture(left);
        }

        public static void Initialize(Action requestScreenshot = null)
        {
            Ryujinx.Input.SDL3.SDL3GamepadDriver.OpenPakControllerConnected += ControllerPlugged;
            Ryujinx.Input.SDL3.SDL3GamepadDriver.OpenPakControllerDisconnected += ControllerUnplugged;

            Ryujinx.Input.SDL3.SDL3GamepadDriver.OpenPakControllerDisconnected += ControllerDisconnected;
            Ryujinx.Input.SDL3.SDL3GamepadDriver.OpenPakControllerBatteryLow += ControllerBatteryLow;
            Ryujinx.Input.SDL3.SDL3GamepadDriver.OpenPakControllerConnected += ControllerConnected;

            _pcBatteryTimer = new Timer(_ => CheckPcBattery(), null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(1));

        }

        private static void ControllerDisconnected(string name) =>
            OpenPakConsoleToasts.Show(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifControllerDisconnected], name, null, PictogramOf(name) + "+flair_disconnected");

        private static void ControllerConnected(string name) =>
            OpenPakConsoleToasts.Show(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifControllerConnected], name, null, PictogramOf(name));

        // ---- The computer's battery (a laptop): low, as the console says it ----

        private static Timer _pcBatteryTimer;
        private static bool _pcBatteryTold;

        private static void CheckPcBattery()
        {
            Ryujinx.HLE.HOS.Services.Ptm.Psm.HostBattery.State state = Ryujinx.HLE.HOS.Services.Ptm.Psm.HostBattery.Read();

            if (state.Plugged || state.Percent > 20)
            {
                _pcBatteryTold = false;

                return;
            }

            if (state.Percent <= 15 && !_pcBatteryTold)
            {
                _pcBatteryTold = true;
                PcBatteryLow(state.Percent);
            }
        }

        /// <summary>The OpenPak server lost (false) or back (true).</summary>
        public static void ServerConnection(bool back) =>
            OpenPakConsoleToasts.Show(
                LocaleManager.Instance[back ? LocaleKeys.Dialog_OpenPak_NotifServerBack : LocaleKeys.Dialog_OpenPak_NotifServerLost],
                LocaleManager.Instance[back ? LocaleKeys.Dialog_OpenPak_NotifServerBackText : LocaleKeys.Dialog_OpenPak_NotifServerLostText],
                Ryujinx.Common.EmbeddedResources.Read("Ryujinx/Assets.UIImages.Logo_OpenPak.png"));

        private static void PcBatteryLow(int percent) =>
            OpenPakConsoleToasts.Show(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifPcBatteryLow],
                string.Format(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifPcBatteryText], percent), null, "fit:flair_battery");

        private static void ControllerBatteryLow(string name, int percent) =>
            OpenPakConsoleToasts.Show(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifBatteryLow], $"{name} ({percent} %)", null, PictogramOf(name) + "+flair_battery");

        /// <summary>A screenshot was saved: its picture as the icon.</summary>
        public static void ScreenshotSaved(byte[] png) =>
            OpenPakConsoleToasts.Show(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifScreenshotSaved],
                LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifScreenshotText], png);

        /// <summary>A download of the OpenPak eShop started, or failed.</summary>
        public static void ShopDownload(string name, bool failed) =>
            OpenPakConsoleToasts.Show(
                LocaleManager.Instance[failed ? LocaleKeys.Dialog_OpenPak_NotifDownloadFailed : LocaleKeys.Dialog_OpenPak_NotifDownloading],
                name, Ryujinx.Common.EmbeddedResources.Read("Ryujinx/Assets.UIImages.Logo_OpenPak.png"));

        // ---- Games added to the library ----

        private static string KnownTitlesPath => Path.Combine(AppDataManager.BaseDirPath, "openpak_known_titles.txt");

        /// <summary>
        /// The games of the library: those never seen before are told (the first time, they are
        /// only remembered: an emulator just installed would announce its whole library).
        /// </summary>
        public static void LibraryLoaded(IEnumerable<(ulong Id, string Name, byte[] Icon)> titles)
        {
            // Two loads ending together would tell the same game twice.
            lock (_knownTitlesLock)
            {
                TellAdded(titles);
            }
        }

        private static readonly object _knownTitlesLock = new();

        private static void TellAdded(IEnumerable<(ulong Id, string Name, byte[] Icon)> titles)
        {
            List<(ulong Id, string Name, byte[] Icon)> list = titles.Where(t => t.Id != 0).ToList();
            HashSet<string> known;
            bool first = !File.Exists(KnownTitlesPath);

            try
            {
                known = first ? [] : File.ReadAllLines(KnownTitlesPath).Where(l => l.Length > 0).ToHashSet();
            }
            catch (Exception)
            {
                return;
            }

            List<(ulong Id, string Name, byte[] Icon)> added = list.Where(t => !known.Contains(t.Id.ToString("X16"))).ToList();

            if (added.Count == 0 && !first)
            {
                return;
            }

            try
            {
                File.WriteAllLines(KnownTitlesPath, known.Concat(added.Select(t => t.Id.ToString("X16"))).Distinct());
            }
            catch (Exception e)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak][notif] known games not kept: {e.Message}");
            }

            if (first)
            {
                return;
            }

            foreach ((ulong id, string name, byte[] icon) in added)
            {
                Logger.Info?.Print(LogClass.Application, $"[OpenPak][notif] game added: {name} ({id:X16})");

                OpenPakConsoleToasts.Show(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NotifGameAdded], name, icon);
            }
        }

    }
}
