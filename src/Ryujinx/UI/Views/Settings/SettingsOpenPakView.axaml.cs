using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using FluentAvalonia.UI.Controls;
using Ryujinx.Ava;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.Systems.Configuration;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Ava.UI.Views.Main;
using Ryujinx.Ava.UI.Controls;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Ava.UI.Models;
using Ryujinx.Ava.UI.ViewModels;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Helper;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AccAccountManager = Ryujinx.HLE.HOS.Services.Account.Acc.AccountManager;
using AccUserProfile = Ryujinx.HLE.HOS.Services.Account.Acc.UserProfile;
using System.Net;

namespace Ryujinx.Ava.UI.Views.Settings
{
    public partial class SettingsOpenPakView : RyujinxControl<SettingsViewModel>
    {
        private readonly ObservableCollection<OpenPakFriendModel> _friends = [];
        private readonly ObservableCollection<OpenPakFriendModel> _requests = [];
        private readonly ObservableCollection<OpenPakHistoryModel> _history = [];
        private bool _loaded;

        public SettingsOpenPakView()
        {
            InitializeComponent();

            FriendsList.ItemsSource = _friends;
            RequestsList.ItemsSource = _requests;
            HistoryList.ItemsSource = _history;

            // In-game notifications toggle: reflects the persisted flag; saves immediately on change.
            NotificationsToggle.IsChecked = OpenPakNotificationSettings.Enabled;

            OpenSiteButton.Click += (_, _) => TryOpenSite("/register");
            SignInButton.Click += async (_, _) => await SignInFromSettings();

            ChangePseudoButton.Click += async (_, _) => await ChangeNickname();
            ChangePpButton.Click += async (_, _) => await ChangeProfileImage();
            AddFriendButton.Click += async (_, _) => await AddFriend();
            AcceptAllButton.Click += async (_, _) => await AcceptAll();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);

            if (OpenPakAccount.Count > 1)
            {
                _loaded = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                {
                    await Ryujinx.Ava.UI.Windows.OpenPakAccountPicker.EnsureChosen(TopLevel.GetTopLevel(this) as Window);
                    Refresh();
                });

                return;
            }

            if (_loaded)
            {
                return;
            }

            _loaded = true;
            Refresh();
        }

        private void Refresh()
        {
            RefreshStartupView();
            RefreshUpdateChannel();

            bool linked = OpenPakAccount.IsLinked;
            NotLinkedPanel.IsVisible = !linked;
            LinkedPanel.IsVisible = linked;

            if (!linked)
            {
                GuestExplainText.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_GuestProfileExplain];
                SignInButton.Content = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LoginDialogSignInButton];
                OpenSiteButton.Content = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_GuestRegisterFullAccount];
                return;
            }

            UsernameText.Text = OpenPakAccount.Username;
            FriendCodeText.Text = OpenPakAccount.FriendCode;
            PidText.Text = "PID " + OpenPakAccount.Pid;
            PseudoBox.Text = OpenPakAccount.Username;

            try
            {
                AccUserProfile prof = FindBoundProfile(RyujinxApp.MainWindow?.AccountManager);
                if (prof?.Image is { Length: > 0 })
                {
                    PpImage.Source = new Bitmap(new MemoryStream(prof.Image));
                }
            }
            catch { /* ignore */ }

            _ = PullAccountProfile();

            _ = LoadSocial();
            _ = LoadHistory();
        }

        private async Task PullAccountProfile()
        {
            try
            {
                (string name, byte[] image) = await OpenPakApi.GetProfileSyncAsync();
                var am = RyujinxApp.MainWindow?.AccountManager;
                AccUserProfile prof = FindBoundProfile(am);

                // Show what the account says FIRST, and unconditionally. This used to return early
                // when no local profile matched the bound uuid, which threw away the name and
                // uuid showed a blank avatar while the website showed the real one.
                if (!string.IsNullOrEmpty(name))
                {
                    UsernameText.Text = name;
                    OpenPakAccount.Save(OpenPakAccount.Pid, name, OpenPakAccount.FriendCode, OpenPakAccount.NexToken, isGuest: OpenPakAccount.IsGuest);
                }

                if (image is { Length: > 0 })
                {
                    PpImage.Source = new Bitmap(new MemoryStream(image));
                }

                // Mirroring onto the local Switch profile is a bonus, not a prerequisite: it only
                // applies when this install actually has the linked profile.
                if (am == null || prof == null)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(name))
                {
                    am.SetUserName(prof.UserId, name);
                }

                if (image is { Length: > 0 })
                {
                    am.SetUserImage(prof.UserId, image);
                }
            }
            catch { /* best effort */ }
        }

        private void NotificationsToggle_Changed(object sender, RoutedEventArgs e)
        {
            OpenPakNotificationSettings.Enabled = NotificationsToggle.IsChecked == true;
        }

        /// <summary>
        /// </summary>
        private void RefreshStartupView()
        {
            Glyph mode = (Glyph)ConfigurationState.Instance.UI.GameListViewMode.Value;

            StartupViewHomeRadio.IsChecked = mode == Glyph.Home;
            StartupViewListRadio.IsChecked = mode == Glyph.List;
            StartupViewGridRadio.IsChecked = mode == Glyph.Grid;
        }

        /// <summary>
        /// </summary>
        private void StartupView_Click(object sender, RoutedEventArgs e)
        {
            Glyph mode = StartupViewListRadio.IsChecked == true ? Glyph.List
                       : StartupViewGridRadio.IsChecked == true ? Glyph.Grid
                       : Glyph.Home;

            ConfigurationState.Instance.UI.GameListViewMode.Value = (int)mode;
        }

        private void RefreshUpdateChannel()
        {
            OpenPakUpdateChannel channel = OpenPakUpdateSettings.EffectiveChannel;

            UpdateChannelStableRadio.IsChecked = channel == OpenPakUpdateChannel.Stable;
            UpdateChannelNightlyRadio.IsChecked = channel == OpenPakUpdateChannel.Nightly;
        }

        private void UpdateChannel_Click(object sender, RoutedEventArgs e)
        {
            OpenPakUpdateChannel channel = UpdateChannelNightlyRadio.IsChecked == true
                ? OpenPakUpdateChannel.Nightly
                : OpenPakUpdateChannel.Stable;

            OpenPakUpdateSettings.SetChannel(channel);
        }

        private async Task LoadSocial()
        {
            (List<OpenPakApi.Friend> friends, List<OpenPakApi.Friend> requests) = await OpenPakApi.GetSocialAsync();

            Fill(_friends, friends);
            Fill(_requests, requests);

            NoFriendsText.IsVisible = _friends.Count == 0;
            RequestsPanel.IsVisible = _requests.Count > 0;

            FriendsCountText.Text = _friends.Count > 0
                ? LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_FriendsOnlineTotalFormat, _friends.Count(f => f.IsOnline), _friends.Count)
                : "";
        }

        private static void Fill(ObservableCollection<OpenPakFriendModel> target, List<OpenPakApi.Friend> source)
        {
            target.Clear();
            foreach (OpenPakApi.Friend f in source)
            {
                byte[] img = null;
                if (!string.IsNullOrEmpty(f.ImageBase64))
                {
                    try { img = Convert.FromBase64String(f.ImageBase64); } catch { /* ignore */ }
                }

                target.Add(new OpenPakFriendModel
                {
                    Pid = f.Pid,
                    Name = f.Name,
                    FriendCode = f.FriendCode,
                    Image = img,
                    OnlineStatus = f.OnlineStatus,
                    AppId = f.AppId,
                    AppDetail = f.AppDetail,
                    ServerGame = f.Game,
                });
            }
        }

        private async Task LoadHistory()
        {
            List<OpenPakApi.HistoryItem> merged = await OpenPakApi.SyncHistoryAsync(OpenPakHistorySync.CollectLocalHistory());

            ApplyAccountTimeToLibrary(merged);

            _history.Clear();
            foreach (OpenPakApi.HistoryItem h in merged)
            {
                byte[] icon = null;
                if (!string.IsNullOrEmpty(h.IconBase64))
                {
                    try { icon = Convert.FromBase64String(h.IconBase64); } catch { /* ignore */ }
                }

                _history.Add(new OpenPakHistoryModel
                {
                    Name = h.Name,
                    Icon = icon,
                    PlayedText = FormatPlayed(h.Seconds),
                    LastText = FormatLast(h.LastPlayed),
                });
            }

            NoHistoryText.IsVisible = _history.Count == 0;
        }

        private void ApplyAccountTimeToLibrary(List<OpenPakApi.HistoryItem> merged)
        {
            var apps = RyujinxApp.MainWindow?.ViewModel?.Applications;
            if (apps == null)
            {
                return;
            }

            bool changed = false;
            foreach (OpenPakApi.HistoryItem h in merged)
            {
                if (string.IsNullOrEmpty(h.TitleId) || h.Seconds <= 0)
                {
                    continue;
                }

                ApplicationData app = null;
                foreach (ApplicationData a in apps)
                {
                    if (string.Equals(a.IdString, h.TitleId, StringComparison.OrdinalIgnoreCase))
                    {
                        app = a;
                        break;
                    }
                }
                if (app == null)
                {
                    continue;
                }

                TimeSpan accountTime = TimeSpan.FromSeconds(h.Seconds);
                if (accountTime <= app.TimePlayed)
                {
                    continue;
                }

                DateTime? last = null;
                if (!string.IsNullOrEmpty(h.LastPlayed) &&
                    DateTime.TryParse(h.LastPlayed, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt))
                {
                    last = dt.ToUniversalTime();
                }

                app.TimePlayed = accountTime;
                if (last.HasValue)
                {
                    app.LastPlayed = last;
                }

                ApplicationLibrary.LoadAndSaveMetaData(app.IdString, m =>
                {
                    m.TimePlayed = accountTime;
                    if (last.HasValue)
                    {
                        m.LastPlayed = last;
                    }
                });
                changed = true;
            }

            if (changed)
            {
                RyujinxApp.MainWindow?.ViewModel?.RefreshView();
            }
        }

        private static string FormatPlayed(long seconds)
        {
            if (seconds < 60)
            {
                return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PlayedBriefly];
            }
            if (seconds < 3600)
            {
                return LocaleManager.GetFormatted(LocaleKeys.Dialog_OpenPak_PlayedMinutesFormat, seconds / 60);
            }
            long hours = seconds / 3600;
            return hours <= 1 ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PlayedOneHourOrMore] : LocaleManager.GetFormatted(LocaleKeys.Dialog_OpenPak_PlayedHoursFormat, hours);
        }

        private static string FormatLast(string iso)
        {
            if (string.IsNullOrEmpty(iso) ||
                !DateTime.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                return "";
            }

            int days = (int)(DateTime.UtcNow.Date - dt.ToUniversalTime().Date).TotalDays;
            if (days <= 0)
            {
                return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PlayedToday];
            }
            if (days == 1)
            {
                return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PlayedYesterday];
            }
            if (days < 30)
            {
                return LocaleManager.GetFormatted(LocaleKeys.Dialog_OpenPak_PlayedDaysAgoFormat, days);
            }
            int months = days / 30;
            return months == 1 ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PlayedOneMonthAgo] : LocaleManager.GetFormatted(LocaleKeys.Dialog_OpenPak_PlayedMonthsAgoFormat, months);
        }

        private async Task SignInFromSettings()
        {
            SignInButton.IsEnabled = false;
            (bool ok, string err) = await MainMenuBarView.CreateGuestProfileAsync(string.Empty);
            SignInButton.IsEnabled = true;

            if (ok)
            {
                Refresh();
            }
            else if (!string.IsNullOrEmpty(err) && err != "cancelled")
            {
                ShowGuestStatus(err, ok: false);
            }
        }

        private void ShowGuestStatus(string text, bool ok)
        {
            GuestStatusText.Text = text;
            GuestStatusText.IsVisible = !string.IsNullOrEmpty(text);
            GuestStatusText.Foreground = new SolidColorBrush(ok ? Color.Parse("#3EE8C8") : Color.Parse("#FF6B6B"));
        }

        private async Task ChangeNickname()
        {
            string name = PseudoBox.Text?.Trim() ?? "";
            if (name.Length == 0)
            {
                return;
            }

            (bool ok, string msg) = await OpenPakApi.SetUsernameAsync(name);
            if (ok)
            {
                OpenPakAccount.Save(OpenPakAccount.Pid, name, OpenPakAccount.FriendCode, OpenPakAccount.NexToken, isGuest: OpenPakAccount.IsGuest);
                UsernameText.Text = name;

                try
                {
                    AccAccountManager am = RyujinxApp.MainWindow?.AccountManager;
                    AccUserProfile prof = FindBoundProfile(am);
                    if (am != null && prof != null)
                    {
                        am.SetUserName(prof.UserId, name);
                    }
                }
                catch { /* ignore */ }

                ShowStatus(LocaleManager.GetFormatted(LocaleKeys.Dialog_OpenPak_NicknameChangedFormat, name), true);
            }
            else
            {
                ShowStatus("✗ " + msg, false);
            }
        }

        private async Task AddFriend()
        {
            string code = FriendCodeBox.Text?.Trim() ?? "";
            if (code.Length == 0)
            {
                return;
            }

            (bool ok, string msg) = await OpenPakApi.AddFriendAsync(code);
            if (ok)
            {
                FriendCodeBox.Text = "";
                ShowStatus(msg, true);
                await LoadSocial();
            }
            else
            {
                ShowStatus("✗ " + msg, false);
            }
        }

        private async void AcceptRequest_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ulong pid })
            {
                await OpenPakApi.AcceptFriendAsync(pid);
                await LoadSocial();
            }
        }

        // [OpenPak] Accepts every pending incoming friend request at once.
        private async Task AcceptAll()
        {
            AcceptAllButton.IsEnabled = false;
            try
            {
                int n = await OpenPakApi.AcceptAllRequestsAsync();
                await LoadSocial();
                ShowStatus(
                    n > 0
                        ? LocaleManager.GetFormatted(LocaleKeys.Dialog_OpenPak_AcceptAllRequestsResultFormat, n)
                        : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AcceptAllRequestsNone],
                    true);
            }
            finally
            {
                AcceptAllButton.IsEnabled = true;
            }
        }

        private async void DeclineRequest_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ulong pid })
            {
                await OpenPakApi.DeclineFriendAsync(pid);
                await LoadSocial();
            }
        }

        private async void RemoveFriend_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ulong pid })
            {
                await OpenPakApi.RemoveFriendAsync(pid);
                await LoadSocial();
            }
        }

        private async Task ChangeProfileImage()
        {
            if (RyujinxApp.MainWindow?.ViewModel == null)
            {
                return;
            }

            IReadOnlyDictionary<string, byte[]> avatars;
            try
            {
                avatars = UserFirmwareAvatarSelectorViewModel.GetAvatars(RyujinxApp.MainWindow.ContentManager, RyujinxApp.MainWindow.VirtualFileSystem);
            }
            catch
            {
                avatars = null;
            }

            if (avatars == null || avatars.Count == 0)
            {
                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AvatarsUnavailableMessage], false);
                return;
            }

            SKColor background = SKColors.White;
            byte[] chosenPng = null;
            FAContentDialog dialog = null;

            // Full background-colour picker (the exact control from Ryujinx's profile image
            // editor): a colour button that opens the full picker (ANY colour), instead of a
            // handful of fixed swatches. The inline preview grid is hidden so only the button
            // shows, opening the picker in a flyout.
            ColorPicker colorPicker = new()
            {
                IsAlphaEnabled = false,
                Color = Colors.White,
            };
            Style hideInline = new(s => s.OfType<Grid>().Name("Root").Child().OfType<DockPanel>().Child().OfType<Grid>());
            hideInline.Setters.Add(new Setter(Avalonia.Visual.IsVisibleProperty, false));
            colorPicker.Styles.Add(hideInline);

            WrapPanel grid = new();
            foreach (KeyValuePair<string, byte[]> kv in avatars)
            {
                byte[] png = kv.Value;
                Button btn = new()
                {
                    Margin = new Thickness(3),
                    Padding = new Thickness(2),
                    Content = new Image { Width = 64, Height = 64, Source = new Bitmap(new MemoryStream(png)) },
                };
                btn.Click += (_, _) =>
                {
                    chosenPng = png;
                    Color c = colorPicker.Color;
                    background = new SKColor(c.R, c.G, c.B);
                    dialog?.Hide();
                };
                grid.Children.Add(btn);
            }

            StackPanel content = new()
            {
                MinWidth = 440,
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_BackgroundColorLabel] },
                    colorPicker,
                    new ScrollViewer { Content = grid, MaxHeight = 340 },
                },
            };

            dialog = new FAContentDialog
            {
                Title = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ChoosePictureDialogTitle],
                Content = content,
                CloseButtonText = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_CancelButton],
            };

            await ContentDialogHelper.ShowAsync(dialog);

            if (chosenPng == null)
            {
                return;
            }

            byte[] jpeg = PngToJpeg(chosenPng, background);

            bool ok = await OpenPakApi.SetProfileImageAsync(jpeg);
            if (ok)
            {
                PpImage.Source = new Bitmap(new MemoryStream(jpeg));

                try
                {
                    AccAccountManager am = RyujinxApp.MainWindow?.AccountManager;
                    AccUserProfile prof = FindBoundProfile(am);
                    if (am != null && prof != null)
                    {
                        am.SetUserImage(prof.UserId, jpeg);
                    }
                }
                catch { /* ignore */ }

                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PictureUpdatedMessage], true);
            }
            else
            {
                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_PictureUpdateFailedMessage], false);
            }
        }

        private static byte[] PngToJpeg(byte[] png, SKColor background)
        {
            using SKBitmap bmp = SKBitmap.Decode(png);
            using SKBitmap flat = new(bmp.Width, bmp.Height);
            using (SKCanvas canvas = new(flat))
            {
                canvas.Clear(background);
                canvas.DrawBitmap(bmp, 0, 0);
            }

            using SKImage image = SKImage.FromBitmap(flat);
            using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 90);

            return data.ToArray();
        }

        private void ShowStatus(string text, bool ok)
        {
            StatusText.Text = text;
            StatusText.Foreground = ok ? Brushes.LightGreen : Brushes.IndianRed;
            StatusText.IsVisible = true;
        }

        private static void TryOpenSite(string path)
        {
            try { OpenHelper.OpenUrl(OpenPakApi.SiteUrl() + path); } catch { /* ignore */ }
        }

        private static AccUserProfile FindBoundProfile(AccAccountManager am)
        {
            string stored = OpenPakAccount.ProfileUserId;
            if (am == null || string.IsNullOrEmpty(stored))
            {
                return null;
            }

            foreach (AccUserProfile p in am.GetAllUsers())
            {
                if (p.UserId.ToString() == stored)
                {
                    return p;
                }
            }

            return null;
        }
    
}
}
