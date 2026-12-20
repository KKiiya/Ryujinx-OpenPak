using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Gommon;
using LibHac.Common;
using LibHac.Ns;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Ava.Systems.Configuration;
using Ryujinx.Ava.UI.Controls;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Ava.UI.ViewModels;
using Ryujinx.Ava.UI.Views.Dialog;
using Ryujinx.Ava.UI.Windows;
using Ryujinx.Ava.Utilities;
using FluentAvalonia.UI.Controls;
using SkiaSharp;
using System.Net.Http;
using System.Text.Json;
using System.Text;
using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using Ryujinx.Common.Helper;
using Ryujinx.Common.Utilities;
using Ryujinx.HLE.HOS.Services.Nfc.AmiiboDecryption;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Ryujinx.Ava.UI.Views.Main
{
    public partial class MainMenuBarView : RyujinxControl<MainWindowViewModel>
    {
        public MainWindow Window { get; private set; }

        public MainMenuBarView()
        {
            InitializeComponent();

            ToggleFileTypesMenuItem.ItemsSource = GenerateToggleFileTypeItems();
            ChangeLanguageMenuItem.ItemsSource = GenerateLanguageMenuItems();
            MiiEditorMenuItem.Command = Commands.Create(OpenMiiEditor);
            CloseRyujinxMenuItem.Command = Commands.Create(() => Window?.Close());
            OpenSettingsMenuItem.Command = Commands.Create(OpenSettings);
            PauseEmulationMenuItem.Command = Commands.Create(() => ViewModel.AppHost?.Pause());
            ResumeEmulationMenuItem.Command = Commands.Create(() => ViewModel.AppHost?.Resume());
            StopEmulationMenuItem.Command = Commands.Create(() => ViewModel.AppHost?.ShowExitPrompt().OrCompleted());
            RestartEmulationMenuItem.Command = Commands.Create(() => ViewModel.RestartEmulation());
            XCITrimmerMenuItem.Command = Commands.Create(XciTrimmerView.Show);
            HomeMenuMenuItem.Command = Commands.Create(() => Window?.LaunchHomeMenu());
            // [OpenPak, diagnostics] Where every thread of the console is, written to the log.
            OpenPakDiagnosticMenuItem.Command = Commands.Create(() =>
            {
                // the device read here (the interface's thread), the threads written elsewhere
                var device = ViewModel.AppHost?.Device;

                if (device != null)
                {
                    System.Threading.Tasks.Task.Run(device.DumpGuestThreads);
                }
            });
            OpenPakLoginMenuItem.Command = Commands.Create(OpenOpenPakAccount);
            OpenPakHomeMenuSettingsMenuItem.Command = Commands.Create(OpenPakHomeMenuWindow.Open);
            OpenPakFriendsMenuItem.Command = Commands.Create(async () =>
            {
                if (await OpenPakAccountPicker.EnsureChosen(Window))
                {
                    OpenPakFriendsWindow.Open();
                }
            });
            OpenPakLobbyMenuItem.Command = Commands.Create(async () =>
            {
                if (await OpenPakAccountPicker.EnsureChosen(Window))
                {
                    OpenPakLobbyWindow.Open(0);
                }
            });
            OpenPakRecentMenuItem.Command = Commands.Create(async () =>
            {
                if (await OpenPakAccountPicker.EnsureChosen(Window))
                {
                    OpenPakLobbyWindow.Open(1);
                }
            });
            OpenPakReportMenuItem.Command = Commands.Create(() => OpenPakReportWindow.Open());
            AboutWindowMenuItem.Command = Commands.Create(AboutView.Show);
            CompatibilityListMenuItem.Command = Commands.Create(() => CompatibilityListWindow.Show());
            LdnGameListMenuItem.Command = Commands.Create(() => LdnGamesListWindow.Show());

            UpdateMenuItem.Command = MainWindowViewModel.UpdateCommand;

            FaqMenuItem.Command =
                SetupGuideMenuItem.Command =
                    LdnGuideMenuItem.Command =
                        OpenPakWikiMenuItem.Command =
                            OpenPakWebsiteMenuItem.Command =
                                OpenPakDiscordMenuItem.Command = Commands.Create<string>(OpenHelper.OpenUrl);

            WindowSize720PMenuItem.Command =
                WindowSize1080PMenuItem.Command =
                    WindowSize1440PMenuItem.Command =
                        WindowSize2160PMenuItem.Command = Commands.Create<string>(ChangeWindowSize);

            LocaleManager.Instance.LocaleChanged += OnLocaleChanged;
        }

        private void OnLocaleChanged()
        {
            ChangeLanguageMenuItem.ItemsSource = GenerateLanguageMenuItems();
            Menu.Close();
        }

        private IEnumerable<CheckBox> GenerateToggleFileTypeItems() =>
            Enum.GetValues<FileTypes>()
                .Select(it => (FileName: Enum.GetName(it)!, FileType: it))
                .Select(it =>
                    new CheckBox
                    {
                        Margin = new Thickness(10, 0, 0, 0),
                        Content = $".{it.FileName}",
                        IsChecked = it.FileType.GetConfigValue(ConfigurationState.Instance.UI.ShownFileTypes),
                        Command = Commands.Create(() => Window.ToggleFileType(it.FileName))
                    }
                );

        private static IEnumerable<MenuItem> GenerateLanguageMenuItems()
        {
            const string LanguagesPath = "Ryujinx/Assets/Languages.json";

            string languageJson = EmbeddedResources.ReadAllText(LanguagesPath);
            string currentLanguageCode = LocaleManager.Instance.CurrentLanguageCode;

            LanguagesJson languages = JsonHelper.Deserialize(languageJson, LanguagesJsonContext.Default.LanguagesJson);

            foreach ((string code, string language) in languages.Languages)
            {
                string languageName = string.IsNullOrEmpty(language) ? code : language;

                MenuItem menuItem = new()
                {
                    Padding = new Thickness(10, 0, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Header = code == currentLanguageCode ? $"{languageName}  ✔" : languageName,
                    Command = Commands.Create(() => MainWindowViewModel.ChangeLanguage(code))
                };

                yield return menuItem;
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);

            if (VisualRoot is MainWindow window)
            {
                Window = window;
                DataContext = ViewModel = window.ViewModel;
            }
        }

        public async Task OpenSettings()
        {
            Window.SettingsWindow = new(Window.VirtualFileSystem, Window.ContentManager);

            Rainbow.Enable();

            if (ViewModel.SelectedApplication is null) // Checks if game data exists
            {
                await StyleableAppWindow.ShowAsync(Window.SettingsWindow);
            }
            else
            {
                bool customConfigExists = File.Exists(Program.GetDirGameUserConfig(ViewModel.SelectedApplication.IdString));

                if (!ViewModel.IsGameRunning || !customConfigExists)
                {
                    await Window.SettingsWindow.ShowDialog(Window); // The game is not running, or if the user configuration does not exist
                }
                else
                {
                    // If there is a custom configuration in the folder
                    await StyleableAppWindow.ShowAsync(new GameSpecificSettingsWindow(ViewModel, customConfigExists));
                }
            }

            Rainbow.Disable();
            Rainbow.Reset();

            Window.SettingsWindow = null;

            ViewModel.LoadConfigurableHotKeys();
        }

        public AppletMetadata MiiEditor => new(ViewModel.ContentManager, LocaleManager.Instance[LocaleKeys.MenuBar_Actions_MiiEditorButton], 0x0100000000001009);

        public async Task OpenMiiEditor()
        {
            if (!MiiEditor.CanStart(out ApplicationData appData, out BlitStruct<ApplicationControlProperty> nacpData))
                return;

            await ViewModel.LoadApplication(appData, ViewModel.IsFullScreen || ViewModel.StartGamesInFullscreen, nacpData);
        }

        private void ScanAmiiboMenuItem_AttachedToVisualTree(object sender, VisualTreeAttachmentEventArgs e)
        {
            if (sender is MenuItem)
                ViewModel.IsAmiiboRequested = ViewModel.AppHost.Device.System.SearchingForAmiibo(out _);
        }

        private void ScanBinAmiiboMenuItem_AttachedToVisualTree(object sender, VisualTreeAttachmentEventArgs e)
        {
            if (sender is MenuItem)
                ViewModel.IsAmiiboBinRequested = ViewModel.IsAmiiboRequested && AmiiboBinReader.HasAmiiboKeyFile;
        }

        private void SkylanderMenuItem_AttachedToVisualTree(object sender, VisualTreeAttachmentEventArgs e)
        {
            if (sender is MenuItem)
            {
                ViewModel.IsSkylanderRequested = ViewModel.AppHost.Device.System.SearchingForSkylander(out _);
                ViewModel.HasSkylander = ViewModel.AppHost.Device.System.HasSkylander(out _);
            }
        }

        private void ChangeWindowSize(string resolution)
        {
            (int resolutionWidth, int resolutionHeight) = resolution.Split(' ', 2)
                .Into(parts =>
                    (int.Parse(parts[0]), int.Parse(parts[1]))
                );

            // Correctly size window when 'TitleBar' is enabled (Nov. 14, 2024)
            double barsHeight = ((Window.StatusBarHeight + Window.MenuBarHeight) +
                (ConfigurationState.Instance.ShowOldUI ? (int)Window.TitleBar.Height : 0));

            double windowWidthScaled = (resolutionWidth * Program.WindowScaleFactor);
            double windowHeightScaled = ((resolutionHeight + barsHeight) * Program.WindowScaleFactor);

            Dispatcher.UIThread.Post(() =>
            {
                ViewModel.WindowState = WindowState.Normal;

                Window.Arrange(new Rect(Window.Position.X, Window.Position.Y, windowWidthScaled, windowHeightScaled));
            });
        }

        // [OpenPak beta] Creates a no-account GUEST online profile: mints the identity on the
        // server (a real persistent PID so online/friends/sync work) and creates/binds the local
        // Ryujinx profile so the player visibly plays as that profile. Shared by the first-run
        public static async Task<(bool ok, string message)> CreateGuestProfileAsync(string nickname)
        {
            (bool ok, string error) = await Ryujinx.Ava.UI.Windows.OpenPakAccountDialog.ShowSignInAsync();
            if (!ok)
            {
                return (false, error);
            }

            try
            {
                await ApplyOpenPakIdentity(
                    RyujinxApp.MainWindow?.AccountManager,
                    RyujinxApp.MainWindow?.ViewModel?.LibHacHorizonManager?.RyujinxClient,
                    OpenPakAccount.Username,
                    OpenPakAccount.NexToken,
                    reuseActiveProfile: true);
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] local profile bind failed: {ex.Message}");
            }

            OpenPakAccount.OnlineBlocked = false;
            return (true, "");
        }

        // [OpenPak] Startup heal for accounts linked WITHOUT a bound local profile. Earlier
        // OAuth logins saved the account but never bound/renamed a Ryujinx profile, so the
        // profile by ProfileServer) stopped matching the OpenPak identity, which let an
        // in-game pseudo diverge from the account. Called once at startup: if a link exists
        // but no local profile carries the account pseudo, apply the identity to the ACTIVE
        // profile (rename + avatar + Mii + "N" badge), preserving its save data. No-op when
        // nothing is linked or a matching profile is already bound.
        internal static async Task HealOpenPakProfileAsync()
        {
            if (!OpenPakAccount.IsLinked)
            {
                return;
            }

            Ryujinx.HLE.HOS.Services.Account.Acc.AccountManager am = RyujinxApp.MainWindow?.AccountManager;
            if (am == null)
            {
                return;
            }

            try
            {
                Ryujinx.HLE.HOS.Services.Account.Acc.UserProfile bound = FindBoundProfile(am);
                if (bound != null && string.Equals(bound.Name, OpenPakAccount.Username, StringComparison.Ordinal))
                {
                    return; // already bound to a profile that carries the account pseudo
                }

                await ApplyOpenPakIdentity(
                    am,
                    RyujinxApp.MainWindow?.ViewModel?.LibHacHorizonManager?.RyujinxClient,
                    OpenPakAccount.Username,
                    OpenPakAccount.NexToken,
                    reuseActiveProfile: true);
            }
            catch (Exception ex)
            {
                Ryujinx.Common.Logging.Logger.Warning?.Print(
                    Ryujinx.Common.Logging.LogClass.Application,
                    $"[OpenPak] startup profile heal failed: {ex.Message}");
            }
        }

        // ApplyOpenPakIdentity ensures a dedicated Ryujinx user-profile exists for the
        // OpenPak account: created on first login (account pseudo + a random avatar, or
        // the profile saved on the account), reused afterwards, and set as the default /
        // the account is authoritative, so a profile saved on it is restored here.
        private static async Task<string> ApplyOpenPakIdentity(Ryujinx.HLE.HOS.Services.Account.Acc.AccountManager am, LibHac.HorizonClient client, string username, string sessionToken, bool reuseActiveProfile = false)
        {
            if (am == null)
            {
                return "";
            }

            var profileInfo = await Ryujinx.Ava.Common.OpenPakApi.GetProfileSyncAsync();
            string name = !string.IsNullOrEmpty(username) ? username : profileInfo.name;
            if (string.IsNullOrEmpty(name))
            {
                name = "OpenPak";
            }

            byte[] image = profileInfo.image is { Length: > 0 } ? profileInfo.image : GenerateRandomAvatar(name);

            byte[] miiBytes = Ryujinx.HLE.HOS.Services.Mii.OpenPakMiiSync.CreateMii();

            Ryujinx.HLE.HOS.Services.Account.Acc.UserProfile bound = FindBoundProfile(am);
            if (bound == null && reuseActiveProfile && am.LastOpenedUser != null &&
                !OpenPakAccount.BelongsToOtherAccount(am.LastOpenedUser.UserId.ToString()))
            {
                bound = am.LastOpenedUser;
            }

            Ryujinx.HLE.HOS.Services.Account.Acc.UserId uid;
            bool created = false;
            if (bound != null)
            {
                uid = bound.UserId;
                am.SetUserName(uid, name);
                am.SetUserImage(uid, image);
            }
            else
            {
                uid = new Ryujinx.HLE.HOS.Services.Account.Acc.UserId(Guid.NewGuid().ToString().Replace("-", string.Empty));
                am.AddUser(name, image, uid);
                created = true;
            }

            am.OpenUser(uid);

            bool miiOk = false;
            if (client != null && miiBytes != null)
            {
                try
                {
                    miiOk = Ryujinx.HLE.HOS.Services.Mii.OpenPakMiiSync.InjectMii(client, miiBytes);
                    if (miiOk)
                    {
                        OpenPakAccount.SetMiiData(Convert.ToBase64String(miiBytes));
                    }
                }
                catch
                {
                }
            }

            string uidText = uid.ToString();
            if (!string.Equals(OpenPakAccount.ProfileUserId, uidText, StringComparison.OrdinalIgnoreCase) ||
                !Ryujinx.OpenPak.OpenPakSession.Linked(uidText))
            {
                (bool linked, string linkError) = await Ryujinx.Ava.Common.OpenPakApi.LinkProfileAsync(uidText);
                if (!linked)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] profile link failed: {linkError}");
                }
            }

            string miiMsg = miiOk ? "\n" + LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ApplyIdentityMiiSyncedMessage] : "";
            return ("\n" + (created
                ? LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_ApplyIdentityProfileCreatedFormat, name)
                : LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_ApplyIdentityProfileSyncedFormat, name))) + miiMsg;
        }

        private static string OpenPakBaseUrl()
        {
            return Ryujinx.Ava.Common.OpenPakApi.SiteUrl();
        }

        // GenerateRandomAvatar builds a pleasant random profile picture (a diagonal
        // self-contained (no firmware needed). SkiaSharp ships with Ryujinx.
        private static byte[] GenerateRandomAvatar(string name)
        {
            const int size = 256;
            int seed = (name ?? string.Empty).GetHashCode() ^ Environment.TickCount;
            Random rnd = new(seed);

            float h = (float)rnd.NextDouble() * 360f;
            SKColor top = SKColor.FromHsv(h, 60f, 80f);
            SKColor bottom = SKColor.FromHsv((h + 28f) % 360f, 72f, 55f);

            using SKSurface surface = SKSurface.Create(new SKImageInfo(size, size));
            SKCanvas canvas = surface.Canvas;

            using (SKPaint grad = new())
            {
                grad.Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(size, size),
                    new[] { top, bottom }, null, SKShaderTileMode.Clamp);
                canvas.DrawRect(new SKRect(0, 0, size, size), grad);
            }

            using (SKPaint silhouette = new() { Color = new SKColor(255, 255, 255, 46), IsAntialias = true })
            {
                canvas.DrawCircle(size / 2f, size * 0.40f, size * 0.18f, silhouette);              // head
                canvas.DrawOval(new SKRect(size * 0.24f, size * 0.60f, size * 0.76f, size * 1.06f), silhouette); // shoulders
            }

            using SKImage img = surface.Snapshot();
            using SKData data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
            return data.ToArray();
        }

        private static Ryujinx.HLE.HOS.Services.Account.Acc.UserProfile FindBoundProfile(Ryujinx.HLE.HOS.Services.Account.Acc.AccountManager am)
        {
            string stored = OpenPakAccount.ProfileUserId;
            if (string.IsNullOrEmpty(stored))
                return null;

            foreach (Ryujinx.HLE.HOS.Services.Account.Acc.UserProfile p in am.GetAllUsers())
            {
                if (p.UserId.ToString() == stored)
                    return p;
            }
            return null;
        }

        // [OpenPak] "OpenPak sign-in": log into an OpenPak account via the
        // account service, store it (OpenPakAccount), so the next game launch presents
        // this account's persistent PID to the private NEX server (= play online as you).
        // settings panel when linked, or the login dialog when not.
        public async Task OpenOpenPakAccount()
        {
            if (OpenPakAccount.IsLinked)
            {
                if (OpenPakAccount.Count > 1)
                {
                    ulong? chosen = await OpenPakAccountPicker.Pick(Window, allowAdd: true);

                    if (chosen == null)
                    {
                        return;
                    }

                    if (chosen != OpenPakAccountPicker.AddAccount)
                    {
                        await AccountPanelThen();
                        return;
                    }
                }
                else if (await ShowOpenPakAccountPanel() != PanelNext.Add)
                {
                    return;
                }
            }

            await SignInOpenPakAccount();
        }

        // What the account panel asks for once it closes.
        private enum PanelNext { None, Add, Switch }

        private async Task AccountPanelThen()
        {
            switch (await ShowOpenPakAccountPanel())
            {
                case PanelNext.Add:
                    await SignInOpenPakAccount();
                    break;
                case PanelNext.Switch:
                    await OpenOpenPakAccount();
                    break;
            }
        }

        // OpenPak website account sign-in and profile binding.
        private async Task SignInOpenPakAccount()
        {
            (bool ok, string error) = await Ryujinx.Ava.UI.Windows.OpenPakAccountDialog.ShowSignInAsync();
            if (!ok)
            {
                if (!string.IsNullOrEmpty(error) && error != "cancelled")
                {
                    await ContentDialogHelper.CreateErrorDialog(error);
                }

                return;
            }

            try
            {
                string idMsg = await ApplyOpenPakIdentity(
                    Window?.AccountManager,
                    ViewModel?.LibHacHorizonManager?.RyujinxClient,
                    OpenPakAccount.Username,
                    OpenPakAccount.NexToken,
                    reuseActiveProfile: true);

                Logger.Info?.Print(LogClass.Application, $"[OpenPak] account signed in{idMsg}");
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] account profile bind failed: {ex.Message}");
            }

            await AccountPanelThen();
        }

        // Settings panel shown when an OpenPak account is already linked.
        private async Task<PanelNext> ShowOpenPakAccountPanel()
        {
            PanelNext next = PanelNext.None;

            byte[] avatar = null;
            try { (_, avatar) = await Ryujinx.Ava.Common.OpenPakApi.GetProfileSyncAsync(); } catch { /* cosmetic */ }

            TextBlock status = new() { Text = "", TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 360, IsVisible = false };

            StackPanel panel = new()
            {
                Spacing = 10,
                MinWidth = 360,
                Children =
                {
                    new TextBlock { Text = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_AccountPanelConnectedAsFormat, OpenPakAccount.Username), FontWeight = Avalonia.Media.FontWeight.Bold, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new TextBlock { Text = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_AccountPanelFriendCodeFormat, OpenPakAccount.FriendCode), TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new TextBlock { Text = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_AccountPanelNetworkIdFormat, OpenPakAccount.Pid), Foreground = Avalonia.Media.Brushes.Gray, FontSize = 12 },
                    MakeOpenSiteButton(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AccountPanelOpenAccountButton], "/account"),
                    status,
                },
            };

            ContentDialog dialog = null;

            StackPanel accounts = new() { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
            Button addAccount = new() { Content = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AccountPickerAdd] };
            addAccount.Click += (_, _) => { next = PanelNext.Add; dialog?.Hide(); };
            accounts.Children.Add(addAccount);

            if (OpenPakAccount.Count > 1)
            {
                Button switchAccount = new() { Content = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AccountPanelSwitchAccount] };
                switchAccount.Click += (_, _) => { next = PanelNext.Switch; dialog?.Hide(); };
                accounts.Children.Add(switchAccount);
            }

            panel.Children.Insert(panel.Children.IndexOf(status), accounts);

            if (avatar is { Length: > 0 })
            {
                panel.Children.Insert(0, new Avalonia.Controls.Border
                {
                    Width = 76,
                    Height = 76,
                    CornerRadius = new Avalonia.CornerRadius(38),
                    ClipToBounds = true,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    Child = new Avalonia.Controls.Image
                    {
                        Source = new Avalonia.Media.Imaging.Bitmap(new System.IO.MemoryStream(avatar)),
                        Stretch = Avalonia.Media.Stretch.UniformToFill,
                    },
                });
            }

            dialog = new()
            {
                Title = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AccountPanelDialogTitle],
                Content = panel,
                PrimaryButtonText = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_DialogCloseButton],
                SecondaryButtonText = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_DialogSignOutButton],
                DefaultButton = ContentDialogButton.Primary,
            };

            // Disconnect inline (a second dialog after this one closes does not render
            // reliably): clear the link, confirm in-place, keep the dialog open.
            dialog.SecondaryButtonClick += (sender, args) =>
            {
                args.Cancel = true;

                // Remove the OpenPak-created profile (its data lives on the account and
                // is re-downloaded on the next login). Never touch the default profile.
                try
                {
                    var am = Window?.AccountManager;
                    if (am != null)
                    {
                        var bound = FindBoundProfile(am);
                        if (bound != null && bound.UserId != Ryujinx.HLE.HOS.Services.Account.Acc.AccountManager.DefaultUserId)
                        {
                            am.DeleteUser(bound.UserId);
                        }
                    }
                }
                catch { /* best effort */ }

                // Remove the account's Mii from the local Mii database.
                try
                {
                    var client = ViewModel?.LibHacHorizonManager?.RyujinxClient;
                    string miiB64 = OpenPakAccount.MiiData;
                    if (client != null && !string.IsNullOrEmpty(miiB64))
                    {
                        Ryujinx.HLE.HOS.Services.Mii.OpenPakMiiSync.RemoveMii(client, Convert.FromBase64String(miiB64));
                    }
                }
                catch { /* best effort */ }

                OpenPakAccount.Clear();
                status.IsVisible = true;
                status.Foreground = Avalonia.Media.Brushes.LightGreen;
                status.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AccountSignedOutMessage];
                sender.IsSecondaryButtonEnabled = false;
            };

            await ContentDialogHelper.ShowAsync(dialog);

            return next;
        }

        // Login dialog shown when no OpenPak account is linked.
        private async Task ShowOpenPakLoginDialog()
        {
            TextBox loginBox = new() { Watermark = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogUsernameOrEmailWatermark], Width = 320 };
            Control passRow = MakePasswordRow(out TextBox passBox);
            StackPanel panel = new()
            {
                Spacing = 12,
                MinWidth = 340,
                Children =
                {
                    new TextBlock { Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogInstructions], TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 360 },
                    loginBox,
                    passRow,
                    MakeOpenSiteButton(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogCreateAccountButton], "/register"),
                },
            };

            TextBlock status = new()
            {
                Text = "",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 360,
                IsVisible = false,
            };
            panel.Children.Add(status);

            ContentDialog dialog = new()
            {
                Title = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogTitle],
                Content = panel,
                PrimaryButtonText = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogSignInButton],
                CloseButtonText = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogCloseButton],
                DefaultButton = ContentDialogButton.Primary,
            };

            // Log in on the primary button WITHOUT closing, showing the result INLINE.
            // (A second ContentDialog opened after this one closes does not render
            // keeps the dialog open during the async login.
            dialog.PrimaryButtonClick += async (sender, args) =>
            {
                var deferral = args.GetDeferral();
                args.Cancel = true; // keep the dialog open to show the result

                status.IsVisible = true;
                status.Foreground = Avalonia.Media.Brushes.Gray;
                status.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogConnecting];

                try
                {
                    (bool ok, string name, string friendCode, string sessionToken, string error) =
                        await OpenPakApiLogin(loginBox.Text?.Trim() ?? "", passBox.Text ?? "");

                    if (ok)
                    {
                        string idMsg = "";
                        try { idMsg = await ApplyOpenPakIdentity(Window?.AccountManager, ViewModel?.LibHacHorizonManager?.RyujinxClient, name, sessionToken); }
                        catch (Exception ex) { idMsg = " (profile: " + ex.Message + ")"; }

                        status.Foreground = Avalonia.Media.Brushes.LightGreen;
                        status.Text = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_LoginDialogSuccessFormat, name, friendCode, idMsg);
                        sender.IsPrimaryButtonEnabled = false;
                    }
                    else
                    {
                        status.Foreground = Avalonia.Media.Brushes.IndianRed;
                        status.Text = "✗ " + error;
                    }
                }
                catch (Exception ex)
                {
                    status.Foreground = Avalonia.Media.Brushes.IndianRed;
                    status.Text = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_LoginDialogServiceUnreachableFormat, ex.Message);
                }

                deferral.Complete();
            };

            await ContentDialogHelper.ShowAsync(dialog);
        }

        // A button (placed inside a dialog) that opens the OpenPak website at a path.
        private static Button MakeOpenSiteButton(string text, string path)
        {
            Button btn = new() { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
            btn.Click += (_, _) =>
            {
                try { OpenHelper.OpenUrl(OpenPakBaseUrl() + path); } catch { /* ignore */ }
            };
            return btn;
        }

        // Password field + an eye toggle to reveal/hide the typed password.
        private static Control MakePasswordRow(out TextBox passBox)
        {
            TextBox box = new() { Watermark = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogPasswordWatermark], PasswordChar = '•', Width = 320 };
            Grid.SetColumn(box, 0);

            PathIcon eyeIcon = new()
            {
                Width = 18,
                Height = 18,
                Opacity = 0.55,
                Data = Avalonia.Media.Geometry.Parse("M12 4.5C7 4.5 2.7 7.6 1 12c1.7 4.4 6 7.5 11 7.5s9.3-3.1 11-7.5C21.3 7.6 17 4.5 12 4.5zm0 12.5a5 5 0 1 1 0-10 5 5 0 0 1 0 10zm0-8a3 3 0 1 0 0 6 3 3 0 0 0 0-6z"),
            };

            Button eyeBtn = new()
            {
                Content = eyeIcon,
                Width = 40,
                Margin = new Thickness(6, 0, 0, 0),
                Background = Avalonia.Media.Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetColumn(eyeBtn, 1);

            bool shown = false;
            eyeBtn.Click += (_, _) =>
            {
                shown = !shown;
                box.PasswordChar = shown ? '\0' : '•';
                eyeIcon.Opacity = shown ? 1.0 : 0.55;
            };

            Grid row = new() { ColumnDefinitions = new ColumnDefinitions("Auto,Auto") };
            row.Children.Add(box);
            row.Children.Add(eyeBtn);

            passBox = box;

            return row;
        }

        private static async Task<(bool ok, string name, string friendCode, string sessionToken, string error)> OpenPakApiLogin(string loginId, string password)
        {
            if (string.IsNullOrEmpty(loginId) || string.IsNullOrEmpty(password))
            {
                return (false, "", "", "", LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogEmptyFieldsError]);
            }

            (bool ok, string error) = await OpenPakApi.SignInAsync(loginId, password);
            if (!ok)
            {
                return (false, "", "", "", error);
            }

            OpenPakWebAccount.Me(out _);
            if (!OpenPakWebAccount.EmailVerified)
            {
                return (false, "", "", "", "Your OpenPak account email is not verified yet.");
            }

            string uid = RyujinxApp.MainWindow?.AccountManager?.LastOpenedUser?.UserId.ToString();
            if (!string.IsNullOrEmpty(uid))
            {
                (bool linked, string linkError) = await OpenPakApi.LinkProfileAsync(uid);
                if (!linked)
                {
                    return (false, "", "", "", linkError);
                }
            }

            return (true, OpenPakAccount.Username, OpenPakAccount.FriendCode, OpenPakAccount.NexToken, "");
        }
    }
}
