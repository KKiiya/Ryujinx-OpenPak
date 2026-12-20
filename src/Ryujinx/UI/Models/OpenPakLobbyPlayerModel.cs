using Avalonia.Media;
using System;

namespace Ryujinx.Ava.UI.Models
{
    //
    public class OpenPakLobbyPlayerModel
    {
        public ulong Pid { get; init; }
        public string Name { get; init; } = "";
        public byte[] Image { get; init; }

        public bool Known { get; init; }

        public bool IsFriend { get; init; }

        public bool Host { get; init; }

        public bool IsMe { get; init; }

        public string GameName { get; init; } = "";
        public string TitleId { get; init; } = "";

        public DateTime SeenAt { get; init; } = DateTime.MinValue;

        public string SeenLine
        {
            get
            {
                if (SeenAt == DateTime.MinValue)
                {
                    return GameName;
                }

                string when = SeenAt.Date == DateTime.Now.Date
                    ? SeenAt.ToString("HH:mm")
                    : SeenAt.ToString("dd/MM HH:mm");

                return string.IsNullOrEmpty(GameName) ? when : $"{when} · {GameName}";
            }
        }

        public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name.Substring(0, 1).ToUpperInvariant();

        public bool HasImage => Image is { Length: > 0 };
        public bool ShowInitial => !HasImage;

        public bool CanAct => Known && !IsMe;

        public bool CanAdd => Known && !IsMe && !IsFriend;

        public bool ShowHostBadge => Host && !IsMe;

        public IBrush NameColor => IsMe ? MeBrush : NormalBrush;

        private static readonly IBrush MeBrush = Brush.Parse("#3EA9FF");
        private static readonly IBrush NormalBrush = Brush.Parse("#FFFFFF");
    }
}
