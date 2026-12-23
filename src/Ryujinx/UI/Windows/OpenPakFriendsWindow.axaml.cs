using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Models;
using Gommon;
using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AccAccountManager = Ryujinx.HLE.HOS.Services.Account.Acc.AccountManager;
using AccUserProfile = Ryujinx.HLE.HOS.Services.Account.Acc.UserProfile;

using Avalonia.Input.Platform;
namespace Ryujinx.Ava.UI.Windows
{
    /// <summary>
    /// [OpenPak] The friends list as its own window, reachable from the menu bar or Ctrl+F.
    ///
    /// It used to live inside Settings, which meant that checking who was online forced the player
    /// through a modal settings dialog mid-session. Everything social now lives here: presence,
    /// requests, and the connection check that answers "is it me or is it them?".
    /// </summary>
    public partial class OpenPakFriendsWindow : StyleableAppWindow
    {
        private readonly ObservableCollection<OpenPakFriendModel> _friends = [];
        private readonly ObservableCollection<OpenPakFriendModel> _requests = [];
        private readonly ObservableCollection<OpenPakGameInviteModel> _invites = [];

        private readonly DispatcherTimer _refreshTimer;
        private CancellationTokenSource _checkCancel;
        private bool _checking;

        // External address is masked (Discord-style spoiler) until the player clicks to reveal it.
        private string _externalEndpoint = "";
        private bool _externalRevealed;

        /// <summary>Only one friends window at a time; a second Ctrl+F just raises the first.</summary>
        private static OpenPakFriendsWindow _current;

        public static void Open()
        {
            if (_current is not null)
            {
                _current.Activate();

                return;
            }

            _current = new OpenPakFriendsWindow();
            _current.Closed += (_, _) => _current = null;
            _current.Show(RyujinxApp.MainWindow);
        }

        public OpenPakFriendsWindow() : base(useCustomTitleBar: true, 37)
        {
            Title = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendsWindowTitle];

            InitializeComponent();

            FriendsList.ItemsSource = _friends;
            RequestsList.ItemsSource = _requests;
            InvitesList.ItemsSource = _invites;

            CopyCodeButton.Click += CopyCode_Click;
            AddFriendButton.Click += async (_, _) => await AddFriend();
            CheckButton.Click += async (_, _) => await RunCheck();
            AcceptAllButton.Click += async (_, _) => await AcceptAll();

            // Click the spoiler block to reveal the external address (stays revealed until the
            // next connection check re-masks it).
            ExternalReveal.PointerPressed += (_, _) =>
            {
                _externalRevealed = true;
                ApplyExternalMask();
            };

            // no list at all. 20s matches what the account server itself considers fresh.
            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            _refreshTimer.Tick += async (_, _) =>
            {
                RefreshOwnStatus();

                await LoadSocialAndInvites();
            };
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);

            MyName.Text = OpenPakAccount.Username;
            MyFriendCode.Text = OpenPakAccount.FriendCode;

            _ = LoadAvatarAsync();
            RefreshOwnStatus();

            // Launching or closing a game changes what friends see of you; reflect it live rather
            // than showing a status that is only true until you start playing.
            TitleIDs.CurrentApplication.Event += OnCurrentApplicationChanged;
            OpenPakGameInvites.Changed += RefreshInvites;

            _refreshTimer.Start();

            _ = LoadSocialAndInvites();
            _ = RunCheck();
        }

        protected override void OnClosed(EventArgs e)
        {
            TitleIDs.CurrentApplication.Event -= OnCurrentApplicationChanged;
            OpenPakGameInvites.Changed -= RefreshInvites;

            _refreshTimer.Stop();
            _checkCancel?.Cancel();
            _checkCancel?.Dispose();

            base.OnClosed(e);
        }

        private void OnCurrentApplicationChanged(object sender, ReactiveEventArgs<Optional<string>> e)
            => Dispatcher.UIThread.Post(RefreshOwnStatus);

        /// <summary>
        /// Mirrors back the presence your friends actually see of you.
        ///
        /// Must agree with what OpenPakFriends.PublishGame posts: with the emulator open and an
        /// account linked you are Online (1) even with no game running, and OnlinePlay (2) once a
        /// game starts. Showing yourself "Offline" here while friends see you Online would make
        /// the window contradict itself.
        /// </summary>
        private void RefreshOwnStatus()
        {
            bool linked = OpenPakAccount.IsLinked;

            Optional<string> current = TitleIDs.CurrentApplication.Value;
            string game = current.HasValue ? OpenPakGameNames.Resolve(current.Value) : null;

            MyStatusDot.Fill = Brush.Parse(linked ? "#33E86B" : "#55808080");

            if (!linked)
            {
                MyStatusText.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendOffline];

                return;
            }

            if (game is null)
            {
                MyStatusText.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendOnline];

                return;
            }

            string detail = OpenPakFriends.CurrentAppDetail ?? "";

            MyStatusText.Text = string.IsNullOrEmpty(detail)
                ? LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_FriendPlayingFormat, game)
                : LocaleManager.Instance.UpdateAndGetDynamicValue(
                    LocaleKeys.Dialog_OpenPak_FriendPlayingDetailFormat, game, detail);
        }

        /// <summary>
        /// Loads the avatar from the ACCOUNT, which is the same picture the website shows and the
        /// same one friends see of you.
        ///
        /// Reading the local Switch profile instead looks equivalent and is not: the two are only
        /// The account is the single source of truth here.
        /// </summary>
        private async Task LoadAvatarAsync()
        {
            try
            {
                (string _, byte[] image) = await OpenPakApi.GetProfileSyncAsync();

                if (image is { Length: > 0 })
                {
                    MyAvatar.Source = new Bitmap(new MemoryStream(image));

                    return;
                }

                // No picture on the account: fall back to the bound local profile rather than an
                AccUserProfile profile = FindBoundProfile();
                if (profile?.Image is { Length: > 0 })
                {
                    MyAvatar.Source = new Bitmap(new MemoryStream(profile.Image));
                }
            }
            catch
            {
                // No avatar is a cosmetic loss; never let it stop the window from opening.
            }
        }

        /// <summary>The local profile this OpenPak account is linked to, or null when none matches.</summary>
        private static AccUserProfile FindBoundProfile()
        {
            AccAccountManager am = RyujinxApp.MainWindow?.AccountManager;
            string bound = OpenPakAccount.ProfileUserId;

            if (am is null || string.IsNullOrEmpty(bound))
            {
                return null;
            }

            return am.GetAllUsers().FirstOrDefault(p => p.UserId.ToString() == bound);
        }

        private async Task LoadSocial()
        {
            (List<OpenPakApi.Friend> friends, List<OpenPakApi.Friend> requests) = await OpenPakApi.GetSocialAsync();

            // Online first, then by name: the people you can actually play with right now belong at
            // the top, and stable alphabetical ordering keeps the list from jumping around on each
            // refresh.
            // Favorites first, then online, then alphabetical: the people you care about most and
            // can play with right now belong at the top.
            Fill(_friends, friends.OrderByDescending(f => f.Favorite).ThenByDescending(f => f.IsOnline).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
            Fill(_requests, requests);

            // Tell the background watcher what is on screen: a request the player is looking at
            // right now must not pop a notification behind the window.
            OpenPakFriendRequestWatcher.Sync(_requests.Select(r => r.Pid));

            int online = _friends.Count(f => f.IsOnline);

            NoFriendsText.IsVisible = _friends.Count == 0;
            RequestsPanel.IsVisible = _requests.Count > 0;

            OnlineCountText.Text = _friends.Count > 0
                ? LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_FriendsOnlineTotalFormat, online, _friends.Count)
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
                    Favorite = f.Favorite,
                });
            }
        }

        private async Task RunCheck()
        {
            if (_checking)
            {
                return;
            }

            _checking = true;
            CheckButton.IsEnabled = false;
            CheckButton.Content = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NetworkCheckTesting];

            try
            {
                _checkCancel?.Dispose();
                _checkCancel = new CancellationTokenSource();

                OpenPakNetworkCheck.Result result = await OpenPakNetworkCheck.CheckAsync(_checkCancel.Token);

                CheckResults.IsVisible = true;

                LatencyValue.Text = result.Reachable
                    ? $"{result.LatencyMs} ms"
                    : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LatencyUnreachable];
                LatencyValue.Foreground = Brush.Parse(result.LatencyColor);

                (LocaleKeys label, LocaleKeys hint) = result.Nat switch
                {
                    OpenPakNetworkCheck.NatType.Open =>
                        (LocaleKeys.Dialog_OpenPak_NatOpen, LocaleKeys.Dialog_OpenPak_NatOpenTooltip),
                    OpenPakNetworkCheck.NatType.Strict =>
                        (LocaleKeys.Dialog_OpenPak_NatStrict, LocaleKeys.Dialog_OpenPak_NatStrictTooltip),
                    _ => (LocaleKeys.Dialog_OpenPak_NatUnknown, LocaleKeys.Dialog_OpenPak_NatUnknownTooltip),
                };

                NatValue.Text = LocaleManager.Instance[label];
                NatValue.Foreground = Brush.Parse(result.NatColor);
                NatDot.Fill = Brush.Parse(result.NatColor);

                NatHint.Text = LocaleManager.Instance[hint];
                NatHint.IsVisible = true;

                _externalEndpoint = result.ExternalEndpoint ?? "";
                _externalRevealed = false; // re-mask on every fresh check
                ApplyExternalMask();
            }
            finally
            {
                _checking = false;
                CheckButton.IsEnabled = true;
                CheckButton.Content = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_NetworkCheckButton];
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
                        ? LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_AcceptAllRequestsResultFormat, n.ToString())
                        : LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_AcceptAllRequestsNone],
                    true);
            }
            finally
            {
                AcceptAllButton.IsEnabled = true;
            }
        }

        // [OpenPak] Renders the external address as a Discord-style spoiler: a grey block hides it
        // until the player clicks. Hidden entirely when the check didn't yield an endpoint.
        private void ApplyExternalMask()
        {
            if (string.IsNullOrEmpty(_externalEndpoint))
            {
                ExternalRow.IsVisible = false;

                return;
            }

            ExternalRow.IsVisible = true;
            ExternalLabel.Text = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ExternalAddressLabel] + ":";
            ExternalValue.Text = _externalEndpoint;

            if (_externalRevealed)
            {
                ExternalReveal.Background = Brushes.Transparent;
                ExternalValue.Opacity = 0.85;
            }
            else
            {
                // Grey block over the address until the player clicks it.
                ExternalReveal.Background = Brush.Parse("#99808080");
                ExternalValue.Opacity = 0;
            }
        }

        private async void CopyCode_Click(object sender, RoutedEventArgs e)
        {
            if (Clipboard is not null && !string.IsNullOrEmpty(OpenPakAccount.FriendCode))
            {
                await Clipboard.SetTextAsync(OpenPakAccount.FriendCode);
            }
        }

        private async Task AddFriend()
        {
            string code = AddFriendBox.Text?.Trim();
            if (string.IsNullOrEmpty(code))
            {
                return;
            }

            (bool ok, string message) = await OpenPakApi.AddFriendAsync(code);

            ShowStatus(message, ok);

            if (ok)
            {
                AddFriendBox.Text = "";

                await LoadSocial();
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

        private async void Favorite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ulong pid })
            {
                // Toggle from the current state; the server persists it and both the emulator and
                // the website read it back from /api/friends, so the star stays in sync everywhere.
                bool newState = _friends.FirstOrDefault(f => f.Pid == pid) is not { Favorite: true };
                await OpenPakApi.SetFavoriteAsync(pid, newState);
                await LoadSocial();
            }
        }

        // Friends first: invite rows borrow the sender's picture from the friends list.
        private async Task LoadSocialAndInvites()
        {
            await LoadSocial();
            await OpenPakGameInvites.RefreshAsync();
            RefreshInvites();
        }

        private void RefreshInvites()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _invites.Clear();
            foreach (OpenPakApi.GameInvitation invite in OpenPakGameInvites.Pending())
            {
                long minutes = Math.Max(1, (invite.ExpiresAt - now + 59) / 60);
                _invites.Add(new OpenPakGameInviteModel
                {
                    Id = invite.Id,
                    Name = invite.SenderName,
                    Detail = LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.Dialog_OpenPak_GameInviteLeftFormat,
                        OpenPakGameInvites.GameName(invite.TitleId), minutes),
                    Image = _friends.FirstOrDefault(f => f.Pid == invite.SenderPid)?.Image,
                });
            }

            InvitesPanel.IsVisible = _invites.Count > 0;
        }

        private void AcceptInvite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string id })
            {
                string error = OpenPakGameInvites.Accept(id);
                if (error != null)
                {
                    ShowStatus(error, false);
                }
                else
                {
                    Close(); // Get out of the game's way while it joins.
                }
            }
        }

        private void DeclineInvite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string id })
            {
                OpenPakGameInvites.Decline(id);
            }
        }

        private void ShowStatus(string text, bool ok)
        {
            StatusText.Text = text;
            StatusText.Foreground = Brush.Parse(ok ? "#3EE8C8" : "#E8333E");
            StatusText.IsVisible = !string.IsNullOrEmpty(text);
        }
    }
}
