using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Models;
using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Ryujinx.Ava.UI.Windows
{
    /// <summary>
    ///
    /// </summary>
    public partial class OpenPakLobbyWindow : StyleableAppWindow
    {
        private readonly ObservableCollection<OpenPakLobbyPlayerModel> _lobby = [];
        private readonly ObservableCollection<OpenPakLobbyPlayerModel> _recent = [];

        private readonly DispatcherTimer _refreshTimer;

        private string _lobbySig = "";
        private string _recentSig = "";

        private ulong _reportTarget;

        private string _reportReason = "";

        private readonly Dictionary<ulong, string> _friendCodes = [];

        private static OpenPakLobbyWindow _current;

        public static void Open() => Open(0);

        public static void Open(int tab)
        {
            if (_current is not null)
            {
                _current.SelectTab(tab);
                _current.Activate();

                return;
            }

            _current = new OpenPakLobbyWindow();
            _current.Closed += (_, _) => _current = null;
            _current.SelectTab(tab);
            _current.Show(RyujinxApp.MainWindow);
        }

        public OpenPakLobbyWindow() : base(useCustomTitleBar: true, 37)
        {
            Title = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LobbyWindowTitle];

            InitializeComponent();

            LobbyList.ItemsSource = _lobby;
            RecentList.ItemsSource = _recent;

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _refreshTimer.Tick += async (_, _) => await Refresh();
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);

            SelectTab(RecentPanel.IsVisible ? 1 : 0);
            _refreshTimer.Start();
            _ = Refresh();
        }

        protected override void OnClosed(EventArgs e)
        {
            _refreshTimer.Stop();

            base.OnClosed(e);
        }

        private async Task Refresh()
        {
            await LoadLobby();
            await LoadRecent();
        }

        private async Task LoadLobby()
        {
            OpenPakApi.OpenPakLobby lobby = await OpenPakApi.GetMyLobbyAsync();

            if (!lobby.InLobby)
            {
                _lobby.Clear();
                _lobbySig = "";
                NoLobbyText.IsVisible = true;
                LobbyScroll.IsVisible = false;
                LobbyGameText.Text = "—";
                LobbyStateText.Text = "";

                return;
            }

            NoLobbyText.IsVisible = false;
            LobbyScroll.IsVisible = true;
            LobbyGameText.Text = GetGameName(lobby.TitleId);
            LobbyStateText.Text = FormatStateLine(lobby);

            _lobbySig = await Fill(_lobby, lobby.Players, _lobbySig, showGame: false);
        }

        /// <summary>
        /// </summary>
        private static string FormatStateLine(OpenPakApi.OpenPakLobby lobby)
        {
            LocaleKeys? key = lobby.StateCode switch
            {
                "searching" => LocaleKeys.Dialog_OpenPak_LobbyStateSearching,
                "matched" => LocaleKeys.Dialog_OpenPak_LobbyStateMatched,
                _ => null,
            };

            if (key is null)
            {
                return LocaleManager.Instance.UpdateAndGetDynamicValue(
                    LocaleKeys.Dialog_OpenPak_LobbyCountFormat, lobby.Count, lobby.Max);
            }

            return LocaleManager.Instance.UpdateAndGetDynamicValue(
                LocaleKeys.Dialog_OpenPak_LobbyStateFormat,
                lobby.Count, lobby.Max, LocaleManager.Instance[key.Value]);
        }

        private async Task LoadRecent()
        {
            List<OpenPakApi.OpenPakPlayer> players = await OpenPakApi.GetRecentPlayersAsync();

            if (players.Count == 0 && _recent.Count > 0)
            {
                return;
            }

            NoRecentText.IsVisible = players.Count == 0;
            RecentScroll.IsVisible = players.Count > 0;

            _recentSig = await Fill(_recent, players, _recentSig, showGame: true);
        }

        private async Task<string> Fill(
            ObservableCollection<OpenPakLobbyPlayerModel> target,
            List<OpenPakApi.OpenPakPlayer> source,
            string previousFingerprint,
            bool showGame)
        {
            Dictionary<ulong, byte[]> images = [];
            foreach (OpenPakApi.OpenPakPlayer p in source)
            {
                images[p.Pid] = await OpenPakApi.GetAvatarAsync(p.Pid, p.AvatarUrl);
            }

            StringBuilder sb = new();
            foreach (OpenPakApi.OpenPakPlayer p in source)
            {
                sb.Append(p.Pid).Append('|').Append(p.Name).Append('|')
                  .Append(p.Host).Append('|').Append(p.TitleId).Append('|')
                  .Append(p.SeenAt.Ticks).Append('|')
                  .Append(images.GetValueOrDefault(p.Pid) is { Length: > 0 }).Append(';');
            }
            string fingerprint = sb.ToString();

            foreach (OpenPakApi.OpenPakPlayer p in source)
            {
                if (!string.IsNullOrEmpty(p.FriendCode))
                {
                    _friendCodes[p.Pid] = p.FriendCode;
                }
            }

            if (fingerprint == previousFingerprint && target.Count == source.Count)
            {
                return fingerprint;
            }

            target.Clear();
            foreach (OpenPakApi.OpenPakPlayer p in source)
            {
                target.Add(new OpenPakLobbyPlayerModel
                {
                    Pid = p.Pid,
                    Name = string.IsNullOrEmpty(p.Name) ? $"#{p.Pid}" : p.Name,
                    Image = images.GetValueOrDefault(p.Pid),
                    Known = p.Known,
                    Host = p.Host,
                    IsMe = p.IsMe,
                    GameName = showGame ? GetGameName(p.TitleId) : "",
                    SeenAt = p.SeenAt,
                });
            }

            return fingerprint;
        }

        private static string GetGameName(string titleId)
        {
            if (string.IsNullOrEmpty(titleId))
            {
                return "";
            }

            return titleId.ToLowerInvariant() switch
            {
                "0100152000022000" => "Mario Kart 8 Deluxe",
                "01006a800016e000" => "Super Smash Bros. Ultimate",
                "0100f8f0000a2000" or "01003bc0000a0000" or "01003c700009c000" or "01003c700009c800" => "Splatoon 2",
                "01006f8002326000" => "Animal Crossing: New Horizons",
                "0100dca0064a6000" => "Luigi's Mansion 3",
                "0100c2500fc20000" => "Splatoon 3",
                "01006bd001e06000" => "Minecraft",
                _ => titleId,
            };
        }

        private async void AddFriend_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: ulong pid })
            {
                return;
            }

            if (!_friendCodes.TryGetValue(pid, out string code) || string.IsNullOrEmpty(code))
            {
                ShowMainStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LobbyAddFailed], false);

                return;
            }

            (bool ok, string message) = await OpenPakApi.AddFriendAsync(code);
            ShowMainStatus(
                ok ? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_LobbyAddSent] : message,
                ok);
        }

        // --- reporting ----------------------------------------------------------

        private static readonly Dictionary<string, (LocaleKeys Label, LocaleKeys Desc, LocaleKeys Hint)> _reportReasons = new()
        {
            ["cheating"] = (LocaleKeys.Dialog_OpenPak_ReportReasonCheating,
                            LocaleKeys.Dialog_OpenPak_ReportReasonCheatingDesc,
                            LocaleKeys.Dialog_OpenPak_ReportCommentHintCheating),
            ["name"] = (LocaleKeys.Dialog_OpenPak_ReportReasonName,
                        LocaleKeys.Dialog_OpenPak_ReportReasonNameDesc,
                        LocaleKeys.Dialog_OpenPak_ReportCommentHintName),
            ["name_mismatch"] = (LocaleKeys.Dialog_OpenPak_ReportReasonNameMismatch,
                                 LocaleKeys.Dialog_OpenPak_ReportReasonNameMismatchDesc,
                                 LocaleKeys.Dialog_OpenPak_ReportCommentHintMismatch),
            ["avatar"] = (LocaleKeys.Dialog_OpenPak_ReportReasonAvatar,
                          LocaleKeys.Dialog_OpenPak_ReportReasonAvatarDesc,
                          LocaleKeys.Dialog_OpenPak_ReportCommentHintAvatar),
            ["harassment"] = (LocaleKeys.Dialog_OpenPak_ReportReasonHarassment,
                              LocaleKeys.Dialog_OpenPak_ReportReasonHarassmentDesc,
                              LocaleKeys.Dialog_OpenPak_ReportCommentHintHarassment),
            ["griefing"] = (LocaleKeys.Dialog_OpenPak_ReportReasonGriefing,
                            LocaleKeys.Dialog_OpenPak_ReportReasonGriefingDesc,
                            LocaleKeys.Dialog_OpenPak_ReportCommentHint),
            ["impersonation"] = (LocaleKeys.Dialog_OpenPak_ReportReasonImpersonation,
                                 LocaleKeys.Dialog_OpenPak_ReportReasonImpersonationDesc,
                                 LocaleKeys.Dialog_OpenPak_ReportCommentHint),
            ["other"] = (LocaleKeys.Dialog_OpenPak_ReportReasonOther,
                         LocaleKeys.Dialog_OpenPak_ReportReasonOtherDesc,
                         LocaleKeys.Dialog_OpenPak_ReportCommentHint),
        };

        private void Report_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: ulong pid })
            {
                return;
            }

            OpenPakLobbyPlayerModel player =
                _lobby.FirstOrDefault(p => p.Pid == pid) ?? _recent.FirstOrDefault(p => p.Pid == pid);

            _reportTarget = pid;
            _reportReason = "";

            ReportTargetText.Text = player?.Name ?? $"#{pid}";
            ReportTargetSubText.Text = player?.SeenLine ?? "";
            ReportInitialText.Text = player?.Initial ?? "?";
            PlaceAvatar(player?.Image);

            ReportCommentBox.Text = "";
            ShowReportStep1();

            ShowMainStatus("", true);
            ReportOverlay.IsVisible = true;
        }

        private void PlaceAvatar(byte[] bytes)
        {
            if (bytes is not { Length: > 0 })
            {
                ReportAvatarImage.Source = null;
                ReportAvatarImage.IsVisible = false;
                ReportInitialText.IsVisible = true;

                return;
            }

            try
            {
                using MemoryStream stream = new(bytes);
                ReportAvatarImage.Source = new Bitmap(stream);
                ReportAvatarImage.IsVisible = true;
                ReportInitialText.IsVisible = false;
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] avatar decode failed: {ex.Message}");
                ReportAvatarImage.IsVisible = false;
                ReportInitialText.IsVisible = true;
            }
        }

        private void ShowReportStep1()
        {
            ReportModalSubtitleText.IsVisible = true;
            ReportReasonScroll.IsVisible = true;
            ReportChosenBox.IsVisible = false;
            ReportCommentArea.IsVisible = false;
            ReportBackButton.IsVisible = false;
            ReportSendButton.IsVisible = false;
            ShowModalStatus("", true);
        }

        private void ReportReason_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string reason } || !_reportReasons.TryGetValue(reason, out var details))
            {
                return;
            }

            _reportReason = reason;

            ReportChosenText.Text = LocaleManager.Instance[details.Label];
            ReportChosenDescText.Text = LocaleManager.Instance[details.Desc];
            ReportCommentBox.Watermark = LocaleManager.Instance[details.Hint];

            ReportModalSubtitleText.IsVisible = false;
            ReportReasonScroll.IsVisible = false;
            ReportChosenBox.IsVisible = true;
            ReportCommentArea.IsVisible = true;
            ReportBackButton.IsVisible = true;
            ReportSendButton.IsVisible = true;
            ReportCommentBox.Focus();
        }

        private void ReportBack_Click(object sender, RoutedEventArgs e)
        {
            _reportReason = "";
            ShowReportStep1();
        }

        private void ReportCancel_Click(object sender, RoutedEventArgs e) => CloseModal();

        /// <summary>
        /// </summary>
        private void ReportOverlay_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (ReferenceEquals(e.Source, ReportOverlay))
            {
                CloseModal();
            }
        }

        private void CloseModal()
        {
            _reportTarget = 0;
            _reportReason = "";
            ReportOverlay.IsVisible = false;
        }

        private async void ReportSend_Click(object sender, RoutedEventArgs e)
        {
            if (_reportTarget == 0 || string.IsNullOrEmpty(_reportReason))
            {
                return;
            }

            ulong target = _reportTarget;

            ReportSendButton.IsEnabled = false;
            (bool ok, string error) = await OpenPakApi.ReportPlayerAsync(target, _reportReason, ReportCommentBox.Text ?? "");
            ReportSendButton.IsEnabled = true;

            if (ok)
            {
                CloseModal();
                ShowMainStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ReportSent], true);

                return;
            }

            LocaleKeys key = error switch
            {
                "not_encountered" => LocaleKeys.Dialog_OpenPak_ReportNotEncountered,
                "quota" => LocaleKeys.Dialog_OpenPak_ReportQuota,
                _ => LocaleKeys.Dialog_OpenPak_ReportFailed,
            };

            Logger.Info?.Print(LogClass.Application, $"[OpenPak] report refused: {error}");
            ShowModalStatus(LocaleManager.Instance[key], false);
        }

        private void ShowModalStatus(string text, bool ok)
        {
            StatusText.Text = text;
            StatusText.Foreground = Brush.Parse(ok ? "#3EE8C8" : "#E8333E");
            StatusText.IsVisible = !string.IsNullOrEmpty(text);
        }

        private void ShowMainStatus(string text, bool ok)
        {
            MainStatusText.Text = text;
            MainStatusText.Foreground = Brush.Parse(ok ? "#3EE8C8" : "#E8333E");
            MainStatusText.IsVisible = !string.IsNullOrEmpty(text);
        }

                private void SelectTab(int index)
        {
            bool lobbyTab = index == 0;

            LobbyPanel.IsVisible = lobbyTab;
            RecentPanel.IsVisible = !lobbyTab;

            TabLobbyButton.Background = lobbyTab ? _ongletActif : _ongletInactif;
            TabRecentButton.Background = lobbyTab ? _ongletInactif : _ongletActif;
            TabLobbyButton.Foreground = lobbyTab ? _texteActif : _texteInactif;
            TabRecentButton.Foreground = lobbyTab ? _texteInactif : _texteActif;
        }

        private void TabLobby_Click(object sender, RoutedEventArgs e) => SelectTab(0);

        private void TabRecent_Click(object sender, RoutedEventArgs e) => SelectTab(1);

        private static readonly IBrush _ongletActif = Brush.Parse("#33FFFFFF");
        private static readonly IBrush _ongletInactif = Brushes.Transparent;
        private static readonly IBrush _texteActif = Brush.Parse("#FFFFFF");
        private static readonly IBrush _texteInactif = Brush.Parse("#99FFFFFF");
    }
}
