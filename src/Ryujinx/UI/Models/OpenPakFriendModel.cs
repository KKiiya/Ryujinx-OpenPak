using Avalonia.Media;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;

namespace Ryujinx.Ava.UI.Models
{
    // friends window).
    public class OpenPakFriendModel
    {
        public ulong Pid { get; init; }
        public string Name { get; init; } = "";
        public string FriendCode { get; init; } = "";
        public byte[] Image { get; init; }

        /// <summary>Live presence: 0 = offline, non-zero = playing.</summary>
        public int OnlineStatus { get; init; }

        /// <summary>Title id the friend is playing, empty when offline.</summary>
        public string AppId { get; init; } = "";

        /// <summary>In-game detail from the play report ("Single Player"); empty for most games.</summary>
        public string AppDetail { get; init; } = "";

        /// <summary>
        /// The game's name as the account server gives it with the presence (the name the website
        /// shows). Used when the title id is unknown locally: without it a friend in Splatoon 3,
        /// absent from the compatibility list, read as a bare "Online" here while the website said
        /// "Playing Splatoon 3" for the same presence.
        /// </summary>
        public string ServerGame { get; init; } = "";

        private string GameName => OpenPakGameNames.Resolve(AppId)
            ?? (string.IsNullOrWhiteSpace(ServerGame) ? null : ServerGame.Trim());

        public bool IsOnline => OnlineStatus != 0;

        /// Drives the Discord-style "active now" overlapping-avatars row.</summary>
        public bool IsInGame => IsOnline && !string.IsNullOrEmpty(AppId);

        /// <summary>
        /// rather than a hex string: every other colour binding in the app is, and a string would
        /// depend on implicit conversion that fails silently into an invisible dot.
        /// </summary>
        public IBrush StatusColor => IsOnline ? OnlineBrush : OfflineBrush;

        /// <summary>Active games are highlighted; only offline friends are muted.</summary>
        public IBrush StatusTextColor => IsOnline ? OnlineBrush : OfflineTextBrush;

        private static readonly IBrush OnlineBrush = Brush.Parse("#33E86B");
        private static readonly IBrush OfflineBrush = Brush.Parse("#55808080");
        private static readonly IBrush OfflineTextBrush = Brush.Parse("#FF9298A1");

        /// <summary>True when this friend is starred as a favorite (synced with the website).</summary>
        public bool Favorite { get; init; }

        /// <summary>Temporary selection state used by the in-game friend invitation picker.</summary>
        public bool IsSelected { get; set; }

        public IBrush FavoriteColor => Favorite ? FavoriteBrush : FavoriteDimBrush;

        private static readonly IBrush FavoriteBrush = Brush.Parse("#F5C518");
        private static readonly IBrush FavoriteDimBrush = Brush.Parse("#55808080");

        /// <summary>
        /// "Playing Splatoon 2" / "Online" / "Offline". Naming the game is the whole point of a
        /// friends list: it tells you whether it is worth inviting them right now.
        /// </summary>
        public string StatusText
        {
            get
            {
                if (!IsOnline)
                {
                    return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendOffline];
                }

                if (string.IsNullOrWhiteSpace(AppId))
                {
                    return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendMainMenu];
                }

                string game = GameName;
                if (game is null)
                {
                    return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendOnline];
                }

                // The detail only exists for the handful of games with a play-report spec; the
                // rest just get their name, which is the honest thing to show.
                return string.IsNullOrEmpty(AppDetail)
                    ? LocaleManager.Instance.UpdateAndGetDynamicValue(
                        LocaleKeys.Dialog_OpenPak_FriendPlayingFormat, game)
                    : LocaleManager.Instance.UpdateAndGetDynamicValue(
                        LocaleKeys.Dialog_OpenPak_FriendPlayingDetailFormat, game, AppDetail);
            }
        }

        public string GameDisplayName
        {
            get
            {
                if (!IsOnline)
                {
                    return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendOffline];
                }

                if (string.IsNullOrWhiteSpace(AppId))
                {
                    return LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendMainMenu];
                }

                return GameName
                    ?? LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_FriendOnline];
            }
        }
    }
}
