using Avalonia.Media;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Helper;
using System;
using System.IO;

namespace Ryujinx.Ava.UI.Windows
{
    /// <summary>
    /// [OpenPak, HOME Menu work] "OpenPak > qLaunch": the settings of the HOME Menu. Each change
    /// is saved at once (OpenPakHomeMenuSettings).
    /// </summary>
    public partial class OpenPakHomeMenuWindow : StyleableAppWindow
    {
        private static OpenPakHomeMenuWindow _open;

        private static string SdCard => Path.Combine(AppDataManager.BaseDirPath, AppDataManager.DefaultSdcardDir);

        public static void Open()
        {
            if (_open != null)
            {
                _open.Activate();

                return;
            }

            _open = new OpenPakHomeMenuWindow();
            _open.Closed += (_, _) => _open = null;
            _open.Show(RyujinxApp.MainWindow);
        }

        public OpenPakHomeMenuWindow() : base(useCustomTitleBar: true, 37)
        {
            Title = "qLaunch";

            InitializeComponent();

            AutoStartCheck.IsChecked = OpenPakHomeMenuSettings.AutoStart;
            BackgroundCheck.IsChecked = OpenPakHomeMenuSettings.LoadInBackground;
            BackgroundCheck.IsEnabled = OpenPakHomeMenuSettings.AutoStart;
            FullscreenCheck.IsChecked = OpenPakHomeMenuSettings.Fullscreen;

            SphairaRadio.IsChecked = OpenPakHomeMenuSettings.AlbumMenu != "hbmenu";
            HbmenuRadio.IsChecked = OpenPakHomeMenuSettings.AlbumMenu == "hbmenu";

            ThemeAutoRadio.IsChecked = OpenPakHomeMenuSettings.Theme == "auto";
            ThemeWhiteRadio.IsChecked = OpenPakHomeMenuSettings.Theme == "white";
            ThemeBlackRadio.IsChecked = OpenPakHomeMenuSettings.Theme == "black";

            ShowAlbumHint();

            // [OpenPak] the HOME Menu as the console has it (taken when it starts again)
            // With another firmware than the one the additions are made for, they are off and the
            // option is locked; with none, the HOME Menu cannot start at all.
            Ryujinx.HLE.FileSystem.SystemVersion firmware = RyujinxApp.MainWindow?.ViewModel.ContentManager.GetCurrentFirmwareVersion();

            OpenPakHomeMenuVanilla.Firmware = firmware == null ? "" : $"{firmware.Major}.{firmware.Minor}.{firmware.Micro}";

            VanillaCheck.IsChecked = OpenPakHomeMenuVanilla.Enabled;
            VanillaCheck.IsEnabled = !OpenPakHomeMenuVanilla.Forced;
            VanillaCheck.IsCheckedChanged += (_, _) => OpenPakHomeMenuVanilla.Enabled = VanillaCheck.IsChecked == true;

            if (firmware == null)
            {
                FirmwareHint.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_HomeMenuNoFirmware];
                FirmwareHint.IsVisible = true;
            }
            else if (OpenPakHomeMenuVanilla.Forced)
            {
                FirmwareHint.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchOtherFirmwareHint]
                    .Replace("{0}", OpenPakHomeMenuVanilla.Firmware)
                    .Replace("{1}", OpenPakHomeMenuVanilla.SupportedFirmware);
                FirmwareHint.IsVisible = true;
            }

            // [OpenPak] the game cards (.xci) as virtual game cards, or as games of the HOME Menu
            XciCardsCheck.IsChecked = Ryujinx.HLE.HOS.OpenPakVirtualCards.Option;
            XciCardsCheck.IsCheckedChanged += (_, _) => Ryujinx.HLE.HOS.OpenPakVirtualCards.Enabled = XciCardsCheck.IsChecked == true;

            AutoStartCheck.IsCheckedChanged += (_, _) =>
            {
                OpenPakHomeMenuSettings.AutoStart = AutoStartCheck.IsChecked == true;
                BackgroundCheck.IsEnabled = AutoStartCheck.IsChecked == true;
            };
            BackgroundCheck.IsCheckedChanged += (_, _) => OpenPakHomeMenuSettings.LoadInBackground = BackgroundCheck.IsChecked == true;
            FullscreenCheck.IsCheckedChanged += (_, _) => OpenPakHomeMenuSettings.Fullscreen = FullscreenCheck.IsChecked == true;

            SphairaRadio.IsCheckedChanged += (_, _) =>
            {
                if (SphairaRadio.IsChecked == true)
                {
                    OpenPakHomeMenuSettings.AlbumMenu = "sphaira";
                    ShowAlbumHint();
                }
            };
            HbmenuRadio.IsCheckedChanged += (_, _) =>
            {
                if (HbmenuRadio.IsChecked == true)
                {
                    OpenPakHomeMenuSettings.AlbumMenu = "hbmenu";
                    ShowAlbumHint();
                }
            };

            ThemeAutoRadio.IsCheckedChanged += (_, _) => { if (ThemeAutoRadio.IsChecked == true) OpenPakHomeMenuSettings.Theme = "auto"; };
            ThemeWhiteRadio.IsCheckedChanged += (_, _) => { if (ThemeWhiteRadio.IsChecked == true) OpenPakHomeMenuSettings.Theme = "white"; };
            ThemeBlackRadio.IsCheckedChanged += (_, _) => { if (ThemeBlackRadio.IsChecked == true) OpenPakHomeMenuSettings.Theme = "black"; };

            OpenSdButton.Click += (_, _) => OpenFolder(SdCard);
            OpenThemesButton.Click += (_, _) => OpenFolder(Path.Combine(SdCard, "themes"));
            ResetThemeButton.Click += (_, _) => PutThemeAside();

            LaunchButton.Click += (_, _) =>
            {
                RyujinxApp.MainWindow?.LaunchHomeMenu();
                Close();
            };
            CloseButton.Click += (_, _) => Close();
        }

        private void ShowAlbumHint()
        {
            string sd = SdCard;
            bool sphaira = File.Exists(Path.Combine(sd, "switch", "sphaira", "sphaira.nro"));
            bool hbmenu = File.Exists(Path.Combine(sd, "hbmenu.nro"));
            string wanted = OpenPakHomeMenuSettings.AlbumMenu;

            AlbumHint.Text = wanted == "hbmenu"
                ? (hbmenu ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchHbmenuPresent] : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchHbmenuMissing])
                : (sphaira ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchSphairaPresent] : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchSphairaMissing]);
        }

        private static void OpenFolder(string path)
        {
            Directory.CreateDirectory(path);
            OpenHelper.OpenFolder(path);
        }

        // The theme is put aside, not deleted: its files go to "atmosphere/themes_retires/<date>".
        private void PutThemeAside()
        {
            string sd = SdCard;
            string aside = Path.Combine(sd, "atmosphere", "themes_retires", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            int moved = 0;

            try
            {
                foreach (string programId in new[] { "0100000000001000", "0100000000001013", "0100000000001007" })
                {
                    string layouts = Path.Combine(sd, "atmosphere", "contents", programId, "romfs", "lyt");

                    if (Directory.Exists(layouts))
                    {
                        Directory.CreateDirectory(Path.Combine(aside, programId));
                        Directory.Move(layouts, Path.Combine(aside, programId, "lyt"));
                        moved++;
                    }
                }

                string patches = Path.Combine(sd, "atmosphere", "exefs_patches", "NxThemesInstaller");

                if (Directory.Exists(patches))
                {
                    Directory.Move(patches, Path.Combine(aside, "NxThemesInstaller"));
                    moved++;
                }

                ShowStatus(moved == 0
                    ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchNoTheme]
                    : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchThemeRemoved], ok: true);
            }
            catch (Exception ex)
            {
                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_QLaunchThemeRemoveFailed] + ex.Message, ok: false);
            }
        }

        private void ShowStatus(string text, bool ok)
        {
            StatusText.Text = text;
            StatusText.Foreground = ok ? Brushes.MediumSeaGreen : Brushes.IndianRed;
            StatusText.IsVisible = true;
        }
    }
}
