using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Ryujinx.Common.Configuration
{
    /// <summary>The OpenPak account state shared by the emulator UI and the HLE account service.</summary>
    public static class OpenPakAccount
    {
        private static readonly object _lock = new();
        private static string _profileUserId = string.Empty;
        private static string _miiData = string.Empty;
        private static bool _loaded;

        private static string LinkPath => Path.Combine(AppDataManager.BaseDirPath ?? ".", "openpak_profile_link.txt");
        private static string MiiPath => Path.Combine(AppDataManager.BaseDirPath ?? ".", "openpak_mii.txt");

        private static void EnsureLoaded()
        {
            lock (_lock)
            {
                if (_loaded)
                {
                    return;
                }

                _loaded = true;
                try
                {
                    if (File.Exists(LinkPath))
                    {
                        _profileUserId = File.ReadAllText(LinkPath).Trim();
                    }

                    if (File.Exists(MiiPath))
                    {
                        _miiData = File.ReadAllText(MiiPath).Trim();
                    }
                }
                catch
                {
                }

                if (string.IsNullOrEmpty(_profileUserId) && !string.IsNullOrEmpty(OpenPakWebAccount.LinkedUid))
                {
                    _profileUserId = OpenPakWebAccount.LinkedUid;
                }

                if (string.IsNullOrEmpty(_profileUserId))
                {
                    string profile = OpenPakConfig.ProfileId();
                    if (!string.IsNullOrEmpty(profile) && OpenPakWebAccount.HasAccount)
                    {
                        _profileUserId = profile;
                    }
                }
            }
        }

        public static ulong Pid
        {
            get
            {
                EnsureLoaded();
                return OpenPakSession.NetworkServiceAccountId(_profileUserId);
            }
        }

        public static string Username
        {
            get
            {
                EnsureLoaded();
                string nickname = OpenPakSession.Nickname(_profileUserId);
                return !string.IsNullOrEmpty(nickname) ? nickname : OpenPakWebAccount.DisplayName;
            }
        }

        public static string FriendCode
        {
            get
            {
                EnsureLoaded();
                return OpenPakSession.FriendCode(_profileUserId);
            }
        }

        public static string NexToken
        {
            get
            {
                EnsureLoaded();
                return OpenPakWebAccount.Bearer;
            }
        }

        public static bool IsGuest => false;

        public static string ProfileUserId
        {
            get
            {
                EnsureLoaded();
                return _profileUserId;
            }
        }

        public static string MiiData
        {
            get
            {
                EnsureLoaded();
                return _miiData;
            }
        }

        public static bool IsLinked
        {
            get
            {
                EnsureLoaded();
                return !OnlineBlocked && OpenPakWebAccount.HasAccount && !string.IsNullOrEmpty(_profileUserId);
            }
        }

        public static bool OnlineBlocked { get; set; }

        public sealed record Stored(ulong Pid, string Username, string FriendCode, string ProfileUserId, bool IsGuest);

        public static event Action ActiveChanged;

        public static IReadOnlyList<Stored> All
        {
            get
            {
                EnsureLoaded();
                if (!OpenPakWebAccount.HasAccount)
                {
                    return Array.Empty<Stored>();
                }

                string uid = _profileUserId;
                ulong pid = OpenPakSession.NetworkServiceAccountId(uid);
                if (pid == 0)
                {
                    pid = 1;
                }

                return [new Stored(pid, Username, FriendCode, uid, false)];
            }
        }

        public static int Count => OpenPakWebAccount.HasAccount ? 1 : 0;

        public static bool Activate(ulong pid)
        {
            EnsureLoaded();
            return OpenPakWebAccount.HasAccount;
        }

        public static bool ActivateForProfile(string userId)
        {
            if (string.IsNullOrEmpty(userId) || !OpenPakWebAccount.HasAccount)
            {
                return false;
            }

            SetProfileUserId(userId);
            return true;
        }

        public static bool BelongsToOtherAccount(string userId)
        {
            EnsureLoaded();
            return OpenPakWebAccount.HasAccount && !string.IsNullOrEmpty(_profileUserId) &&
                   !string.Equals(userId, _profileUserId, StringComparison.OrdinalIgnoreCase);
        }

        public static void Save(ulong pid, string username, string friendCode, string nexToken, bool isGuest = false)
        {
            // Compatibility entry point for older UI paths: account identity is held by OpenPakWebAccount.
        }

        public static void SetProfileUserId(string userId)
        {
            EnsureLoaded();
            lock (_lock)
            {
                _profileUserId = userId ?? string.Empty;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LinkPath));
                    if (string.IsNullOrEmpty(_profileUserId))
                    {
                        if (File.Exists(LinkPath))
                        {
                            File.Delete(LinkPath);
                        }
                    }
                    else
                    {
                        File.WriteAllText(LinkPath, _profileUserId);
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrEmpty(userId) && OpenPakWebAccount.HasAccount)
            {
                OpenPakWebAccount.SetLinkedUid(userId);
            }

            try
            {
                ActiveChanged?.Invoke();
            }
            catch
            {
            }
        }

        public static void SetMiiData(string miiData)
        {
            EnsureLoaded();
            lock (_lock)
            {
                _miiData = miiData ?? string.Empty;
                try
                {
                    File.WriteAllText(MiiPath, _miiData);
                }
                catch
                {
                }
            }
        }

        public static void Reset()
        {
            lock (_lock)
            {
                _profileUserId = string.Empty;
                _miiData = string.Empty;
                _loaded = true;
            }

            try
            {
                if (File.Exists(LinkPath)) File.Delete(LinkPath);
                if (File.Exists(MiiPath)) File.Delete(MiiPath);
            }
            catch
            {
            }

            try
            {
                ActiveChanged?.Invoke();
            }
            catch
            {
            }
        }

        public static void Clear()
        {
            OpenPakWebAccount.SignOut();
            Reset();
        }
    }
}
