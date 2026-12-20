using Ryujinx.Common.Logging;
using System;

namespace Ryujinx.Common.Configuration
{
    /// <summary>
    ///
    ///
    ///
    /// </summary>
    public static class OpenPakCourseWatcher
    {
        public static string Current { get; private set; } = "";

        public static event Action Changed;

        /// <summary>
        /// </summary>
        public static bool Active { get; private set; }

        public static void Start()
        {
            Active = true;
        }

        public static void Stop()
        {
            Active = false;

            if (Current.Length > 0)
            {
                Current = "";
                Notify();
            }
        }

        private static ReadOnlySpan<byte> Pattern => "/Course/"u8;

        /// <summary>
        /// </summary>
        public static void Observe(ReadOnlySpan<byte> path)
        {
            if (!Active || path.Length < 12)
            {
                return;
            }

            int i = path.IndexOf(Pattern);
            if (i < 0)
            {
                return;
            }

            ReadOnlySpan<byte> rest = path[(i + Pattern.Length)..];

            int end = rest.IndexOf((byte)'/');
            if (end <= 0 || end > 40)
            {
                return;
            }

            ReadOnlySpan<byte> name = rest[..end];

            if (MatchesCurrent(name))
            {
                return;
            }

            string found = System.Text.Encoding.ASCII.GetString(name);

            Current = found;
            Logger.Debug?.Print(LogClass.Application, $"[OpenPak] loading course: {found}");
            Notify();
        }

        private static bool MatchesCurrent(ReadOnlySpan<byte> name)
        {
            string c = Current;

            if (c.Length != name.Length)
            {
                return false;
            }

            for (int k = 0; k < name.Length; k++)
            {
                if (c[k] != (char)name[k])
                {
                    return false;
                }
            }

            return true;
        }

        private static void Notify()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Debug?.Print(LogClass.Application, $"[OpenPak] course watcher: {ex.Message}");
            }
        }
    }
}
