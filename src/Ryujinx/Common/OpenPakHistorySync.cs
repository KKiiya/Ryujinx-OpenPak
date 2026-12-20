using Avalonia.Threading;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// [OpenPak] Pushes the local play history (every game ever played, with its play time and last
    /// played date) to the account. Play time is sent periodically and when the tab opens.
    /// </summary>
    public static class OpenPakHistorySync
    {
        private static readonly TimeSpan PushInterval = TimeSpan.FromMinutes(5);

        private static readonly HashSet<string> _iconsOnServer = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _lastPushedState = new(StringComparer.OrdinalIgnoreCase);
        private static bool _stateLoaded;

        private static readonly object _lock = new();
        private static System.Threading.Timer _timer;

        private static string StatePath => Path.Combine(AppDataManager.BaseDirPath, "openpak_history_baseline.txt");

        public static void StartPeriodicPush()
        {
            lock (_lock)
            {
                if (_timer != null)
                {
                    return;
                }

                _timer = new System.Threading.Timer(
                    _ => _ = PushAsync("periodic"),
                    null,
                    PushInterval,
                    PushInterval);
            }

            Logger.Info?.Print(LogClass.Application,
                $"[OpenPak] history: periodic push every {PushInterval.TotalMinutes:0} min");
        }

        public static void StopPeriodicPush()
        {
            lock (_lock)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }

        private static void EnsureStateLoaded(List<OpenPakApi.HistoryItem> currentSnapshot)
        {
            lock (_lock)
            {
                if (_stateLoaded)
                {
                    return;
                }

                _stateLoaded = true;

                try
                {
                    if (File.Exists(StatePath))
                    {
                        foreach (string line in File.ReadAllLines(StatePath))
                        {
                            int eq = line.IndexOf('=');
                            if (eq <= 0)
                            {
                                continue;
                            }
                            _lastPushedState[line[..eq]] = line[(eq + 1)..];
                        }
                        return;
                    }
                }
                catch
                {
                }

                foreach (OpenPakApi.HistoryItem h in currentSnapshot)
                {
                    if (!string.IsNullOrEmpty(h.TitleId))
                    {
                        _lastPushedState[h.TitleId] = h.Seconds + "|" + h.LastPlayed;
                    }
                }

                WriteStateToDisk();

                Logger.Info?.Print(LogClass.Application,
                    $"[OpenPak] history: baseline established ({currentSnapshot.Count} local title(s)), nothing sent on this first pass");
            }
        }

        private static void WriteStateToDisk()
        {
            try
            {
                List<string> lines = [];
                foreach (KeyValuePair<string, string> kv in _lastPushedState)
                {
                    lines.Add(kv.Key + "=" + kv.Value);
                }
                File.WriteAllText(StatePath, string.Join('\n', lines) + "\n");
            }
            catch
            {
            }
        }

        private static List<OpenPakApi.HistoryItem> SelectHistoryToSend(List<OpenPakApi.HistoryItem> local)
        {
            List<OpenPakApi.HistoryItem> output = [];

            lock (_lock)
            {
                foreach (OpenPakApi.HistoryItem h in local)
                {
                    if (string.IsNullOrEmpty(h.TitleId))
                    {
                        continue;
                    }

                    string state = h.Seconds + "|" + h.LastPlayed;
                    bool changed = !_lastPushedState.TryGetValue(h.TitleId, out string seen) || seen != state;
                    bool sendIcon = !string.IsNullOrEmpty(h.IconBase64)
                                    && !_iconsOnServer.Contains(h.TitleId);

                    if (!changed && !sendIcon)
                    {
                        continue;
                    }

                    output.Add(new OpenPakApi.HistoryItem
                    {
                        TitleId = h.TitleId,
                        Name = h.Name,
                        IconBase64 = sendIcon ? h.IconBase64 : "",
                        Seconds = h.Seconds,
                        LastPlayed = h.LastPlayed,
                    });
                }
            }

            return output;
        }

        private static void RecordServerKnownState(List<OpenPakApi.HistoryItem> sent, List<OpenPakApi.HistoryItem> response)
        {
            lock (_lock)
            {
                foreach (OpenPakApi.HistoryItem h in sent)
                {
                    _lastPushedState[h.TitleId] = h.Seconds + "|" + h.LastPlayed;
                }

                foreach (OpenPakApi.HistoryItem h in response)
                {
                    if (!string.IsNullOrEmpty(h.TitleId) && !string.IsNullOrEmpty(h.IconBase64))
                    {
                        _iconsOnServer.Add(h.TitleId);
                    }
                }

                WriteStateToDisk();
            }
        }

        /// <summary>
        /// Every game ever played, with the freshest play time available. The play time of the session
        /// that just ended is written to the title's metadata file by <c>AppHost.Dispose</c> right before
        /// the close hooks run, so we fold that file in (the in-memory <see cref="ApplicationData"/> may
        /// not have been refreshed yet). Reads are done only for titles that already have a metadata file,
        /// so a never-played title never gets a default file created for it.
        /// </summary>
        public static List<OpenPakApi.HistoryItem> CollectLocalHistory()
        {
            List<OpenPakApi.HistoryItem> list = [];

            var apps = RyujinxApp.MainWindow?.ViewModel?.Applications;
            if (apps == null)
            {
                return list;
            }

            foreach (ApplicationData app in apps.ToArray())
            {
                TimeSpan time = app.TimePlayed;
                DateTime? last = app.LastPlayed;

                if (MetadataExists(app.IdString))
                {
                    try
                    {
                        Gommon.Optional<ApplicationMetadata> meta = ApplicationLibrary.LoadAndSaveMetaData(app.IdString);
                        if (meta.HasValue)
                        {
                            if (meta.Value.TimePlayed > time)
                            {
                                time = meta.Value.TimePlayed;
                            }

                            if (meta.Value.LastPlayed.HasValue && (last == null || meta.Value.LastPlayed > last))
                            {
                                last = meta.Value.LastPlayed;
                            }
                        }
                    }
                    catch
                    {
                        // Fall back to the in-memory values.
                    }
                }

                if (last == null && time.TotalSeconds < 1)
                {
                    continue; // never played
                }

                list.Add(new OpenPakApi.HistoryItem
                {
                    TitleId = app.IdString,
                    Name = app.Name,
                    IconBase64 = app.Icon is { Length: > 0 } ? Convert.ToBase64String(app.Icon) : "",
                    Seconds = (long)time.TotalSeconds,
                    LastPlayed = last?.ToUniversalTime().ToString("o") ?? "",
                });
            }

            return list;
        }

        /// <summary>
        /// Push the history to the account. No-op (with a log line) when the account is not linked.
        /// The collection is read on the UI thread (close hooks can fire from the emulation thread).
        /// </summary>
        public static async Task PushAsync(string reason)
        {
            if (!OpenPakAccount.IsLinked)
            {
                Logger.Info?.Print(LogClass.Application, $"[OpenPak] history push skipped ({reason}): account not linked");
                return;
            }

            try
            {
                List<OpenPakApi.HistoryItem> local = Dispatcher.UIThread.CheckAccess()
                    ? CollectLocalHistory()
                    : await Dispatcher.UIThread.InvokeAsync(CollectLocalHistory);

                if (local.Count == 0)
                {
                    Logger.Info?.Print(LogClass.Application, $"[OpenPak] history push skipped ({reason}): nothing played");
                    return;
                }

                EnsureStateLoaded(local);

                List<OpenPakApi.HistoryItem> toSend = SelectHistoryToSend(local);
                if (toSend.Count == 0)
                {
                    Logger.Debug?.Print(LogClass.Application, $"[OpenPak] history push skipped ({reason}): nothing new");
                    return;
                }

                List<OpenPakApi.HistoryItem> merged = await OpenPakApi.SyncHistoryAsync(toSend);
                RecordServerKnownState(toSend, merged);

                int withIcon = toSend.Count(x => !string.IsNullOrEmpty(x.IconBase64));
                Logger.Info?.Print(LogClass.Application,
                    $"[OpenPak] history pushed ({reason}): {toSend.Count} title(s), {withIcon} icon(s)");
            }
            catch (Exception ex)
            {
                Logger.Warning?.Print(LogClass.Application, $"[OpenPak] history push failed ({reason}): {ex.Message}");
            }
        }

        private static bool MetadataExists(string titleId)
        {
            if (string.IsNullOrEmpty(titleId))
            {
                return false;
            }

            try
            {
                return File.Exists(Path.Combine(AppDataManager.GamesDirPath, titleId, "gui", "metadata.json"));
            }
            catch
            {
                return false;
            }
        }
    }
}
