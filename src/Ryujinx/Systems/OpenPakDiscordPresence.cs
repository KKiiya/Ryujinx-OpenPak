using Ryujinx.Ava.Common;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Systems
{
    /// <summary>
    ///
    ///
    /// </summary>
    internal static class OpenPakDiscordPresence
    {
        public sealed class LobbyState
        {
            public bool InLobby;
            public int Players;
            public int Max;

            public string StateCode = "";

            public ulong Id;
        }

        public static LobbyState Current { get; private set; }

        public static event Action Changed;

        private static readonly TimeSpan _interval = TimeSpan.FromSeconds(5);

        private static CancellationTokenSource _cancellation;

        /// <summary>
        /// </summary>
        public static void Start()
        {
            if (_cancellation is not null)
            {
                return;
            }

            if (!OpenPakAccount.IsLinked || OpenPakAccount.IsGuest)
            {
                return;
            }

            _cancellation = new CancellationTokenSource();
            _ = Loop(_cancellation.Token);
        }

        public static void Stop()
        {
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = null;

            if (Current is not null)
            {
                Current = null;
                Notify();
            }
        }

        private static async Task Loop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    OpenPakApi.OpenPakLobby lobby = await OpenPakApi.GetMyLobbyAsync();

                    LobbyState next = lobby.InLobby
                        ? new LobbyState
                        {
                            InLobby = true,
                            Players = lobby.Count,
                            Max = lobby.Max,
                            StateCode = lobby.StateCode ?? "",
                            Id = lobby.Id,
                        }
                        : null;

                    if (HasChanged(Current, next))
                    {
                        Current = next;
                        Notify();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] presence poll: {ex.Message}");
                }

                try
                {
                    await Task.Delay(_interval, token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
            }
        }

        private static bool HasChanged(LobbyState a, LobbyState b)
        {
            if (a is null || b is null)
            {
                return !ReferenceEquals(a, b);
            }

            return a.InLobby != b.InLobby
                || a.Players != b.Players
                || a.Max != b.Max
                || a.Id != b.Id
                || a.StateCode != b.StateCode;
        }

        private static void Notify()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] presence notify: {ex.Message}");
            }
        }
    }
}
