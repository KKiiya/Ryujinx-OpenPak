using LibHac.Common;
using LibHac.Common.Keys;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using LibHac.Ncm;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using LibHac.Tools.Ncm;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ContentType = LibHac.Ncm.ContentType;
using Path = System.IO.Path;

namespace Ryujinx.HLE.HOS
{
    public enum OpenPakShopDownloadState
    {
        Started,
        Installed,
        Failed,
    }

    /// <summary>
    /// The downloads of the OpenPak eShop. The shop page only registers a download and closes: on a
    /// console, the system (nim) then fetches the title. This does that part: it asks the content
    /// servers for the title the way nim does, checks every file against the hashes of the title's
    /// metadata, and keeps the result as an .nsp in a folder of the emulator's library.
    /// </summary>
    public static class OpenPakShopDownloads
    {
        private const string ShopHost = "hac.lp1.savanna.srv.nintendo.net";
        private const string VersionHost = "superfly.hac.lp1.d4c.nintendo.net";
        private const string ContentHost = "atum.hac.lp1.d4c.nintendo.net";
        private const string RightsHost = "dragonst.hac.lp1.dragons.nintendo.net";

        // The server takes the device token of any client: this is the one the sign-in uses.
        private const string RightsClientId = "8f849b5d34778d8e";
        private const string ContentClientId = "93af0acb26258de9";
        private const string ContentVendor = "akamai";

        // Small enough for a slow connection to finish one within the time limit of a request.
        private const int PartSize = 4 * 1024 * 1024;
        private const int PartTries = 4;

        private sealed record Content(string FileName, string Path, long Size, byte[] Hash, byte[] Data);

        private static readonly object _lock = new();
        private static readonly HashSet<string> _waiting = [];
        private static Task _worker = Task.CompletedTask;

        public static string Folder => Path.Combine(AppDataManager.BaseDirPath, "openpak_shop");

        /// <summary>The state of a download: the title's id and name (set by the interface).</summary>
        public static Action<OpenPakShopDownloadState, ulong, string> Changed { get; set; }

        /// <summary>Downloads a title the shop page registered. Titles are fetched one after another.</summary>
        internal static void Start(string taskId, string titleId, string token, KeySet keySet)
        {
            if (!ulong.TryParse(titleId, System.Globalization.NumberStyles.HexNumber, null, out ulong id))
            {
                return;
            }

            titleId = id.ToString("x16");

            lock (_lock)
            {
                if (!_waiting.Add(titleId))
                {
                    return;
                }

                _worker = _worker.ContinueWith(_ => Run(taskId, id, titleId, token, keySet), TaskScheduler.Default);
            }
        }

        private static void Run(string taskId, ulong id, string titleId, string token, KeySet keySet)
        {
            string name = titleId;

            try
            {
                name = NameOf(titleId) ?? titleId;
                Tell(OpenPakShopDownloadState.Started, id, name);

                string path = Download(titleId, name, token, keySet);

                Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak][shop] {name} ({titleId}) installed: {path}");

                // The server's list of downloads: this one is done, no other console has to fetch it.
                OpenPakHttp.Send("POST", ShopHost, $"/ashigaru/api/v1/tasks/{taskId}/progress", "application/json",
                    Encoding.UTF8.GetBytes("{\"state\":\"completed\"}"), [new("Authorization", "Bearer " + token)]);

                Tell(OpenPakShopDownloadState.Installed, id, name);
            }
            catch (Exception e)
            {
                Logger.Error?.Print(LogClass.ServiceAm, $"[OpenPak][shop] {name} ({titleId}) not installed: {e.GetType().Name}: {e.Message}");
                Tell(OpenPakShopDownloadState.Failed, id, name);
            }
            finally
            {
                lock (_lock)
                {
                    _waiting.Remove(titleId);
                }
            }
        }

        private static void Tell(OpenPakShopDownloadState state, ulong id, string name)
        {
            try
            {
                Changed?.Invoke(state, id, name);
            }
            catch (Exception e)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[OpenPak][shop] {state} not shown: {e.Message}");
            }
        }

        private static string NameOf(string titleId)
        {
            OpenPakResponse reply = OpenPakHttp.Get(ShopHost, $"/ashigaru/api/v1/catalog/{titleId}");

            if (reply.Status != 200)
            {
                return null;
            }

            using JsonDocument title = JsonDocument.Parse(reply.Body);

            return title.RootElement.TryGetProperty("name", out JsonElement name) ? name.GetString() : null;
        }

        private static string Download(string titleId, string name, string token, KeySet keySet)
        {
            string edgeToken = OpenPakSession.DauthToken(ContentClientId, ContentVendor);

            // The application and, when the shop has a newer version of it, its update.
            List<Content> contents = [];

            foreach ((string metaId, uint version) in Versions(titleId))
            {
                contents.AddRange(ContentsOf(metaId, version, edgeToken, keySet));
            }

            string rightsToken = RightsToken(titleId, token);

            Directory.CreateDirectory(Folder);

            string path = Path.Combine(Folder, $"{FileNameOf(name)} [{titleId}].nsp");
            string partial = Path.Combine(Folder, titleId + ".part");

            try
            {
                Write(partial, contents, rightsToken);
                File.Move(partial, path, true);
            }
            finally
            {
                File.Delete(partial);
            }

            // The shop renamed the title since it was last downloaded.
            foreach (string old in Directory.GetFiles(Folder, "*.nsp"))
            {
                if (old.EndsWith($"[{titleId}].nsp", StringComparison.OrdinalIgnoreCase) && !old.Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(old);
                }
            }

            return path;
        }

        private static List<(string Id, uint Version)> Versions(string titleId)
        {
            OpenPakResponse reply = OpenPakHttp.Get(VersionHost, $"/v1/a/{titleId}/dv");

            if (reply.Status != 200)
            {
                throw new InvalidDataException($"no version of the title (status {reply.Status})");
            }

            using JsonDocument versions = JsonDocument.Parse(reply.Body);

            return versions.RootElement.EnumerateArray()
                .Where(v => v.GetProperty("title_type").GetString() is "Application" or "Patch")
                .Select(v => (v.GetProperty("title_id").GetString(), v.GetProperty("version").GetUInt32()))
                .ToList();
        }

        // The metadata of a title lists its files, with their sizes and hashes.
        private static List<Content> ContentsOf(string metaId, uint version, string edgeToken, KeySet keySet)
        {
            OpenPakResponse reply = OpenPakHttp.Get(ContentHost, $"/c1/t/a/{metaId}/{version}", [new("X-Nintendo-DenebEdgeToken", edgeToken)]);

            if (reply.Status != 200)
            {
                throw new InvalidDataException($"no metadata of {metaId} v{version} (status {reply.Status})");
            }

            byte[] meta = reply.BodyBytes;
            string metaContentId = Convert.ToHexStringLower(SHA256.HashData(meta).AsSpan(0, 16));

            List<Content> contents = [new($"{metaContentId}.cnmt.nca", null, meta.Length, null, meta)];

            using IFileSystem metaFs = new Nca(keySet, new MemoryStorage(meta)).OpenFileSystem(0, IntegrityCheckLevel.ErrorOnInvalid);

            foreach (DirectoryEntryEx entry in metaFs.EnumerateEntries("/", "*.cnmt"))
            {
                using UniqueRef<IFile> file = new();

                metaFs.OpenFile(ref file.Ref, entry.FullPath.ToU8Span(), OpenMode.Read).ThrowIfFailure();

                foreach (CnmtContentEntry content in new Cnmt(file.Get.AsStream()).ContentEntries)
                {
                    if (content.Type == ContentType.DeltaFragment)
                    {
                        continue;
                    }

                    string contentId = Convert.ToHexStringLower(content.NcaId);

                    contents.Add(new($"{contentId}.nca", $"/c2/{metaId}/c/c/{contentId}", content.Size, content.Hash, null));
                }
            }

            return contents;
        }

        // Allows this account, which got the title in the shop, to fetch the title's files.
        private static string RightsToken(string titleId, string token)
        {
            string deviceToken = OpenPakSession.DauthToken(RightsClientId, string.Empty);
            string body = JsonSerializer.Serialize(new Dictionary<string, string[]>
            {
                ["title_ids"] = [titleId],
                ["na_id_tokens"] = [token],
            });

            OpenPakResponse reply = OpenPakHttp.Send("POST", RightsHost, "/v2/edge_token/issue", "application/json",
                Encoding.UTF8.GetBytes(body), [new("DeviceAuthorization", "Bearer " + deviceToken)]);

            if (reply.Status != 200)
            {
                throw new InvalidDataException($"no download token (status {reply.Status})");
            }

            using JsonDocument answer = JsonDocument.Parse(reply.Body);

            if (answer.RootElement.GetProperty("title_ids").GetArrayLength() == 0)
            {
                throw new UnauthorizedAccessException("the account does not own the title");
            }

            return answer.RootElement.GetProperty("dragons_edge_token").GetString();
        }

        // A package is a list of files (a "PFS0" partition): a header, then the files in order.
        private static void Write(string path, List<Content> contents, string rightsToken)
        {
            byte[] names = Encoding.ASCII.GetBytes(string.Concat(contents.Select(c => c.FileName + "\0")));
            int headerSize = 0x10 + contents.Count * 0x18 + names.Length;

            Array.Resize(ref names, names.Length + (-headerSize & 0x1F));

            using FileStream output = new(path, FileMode.Create, FileAccess.Write);
            using BinaryWriter writer = new(output);

            writer.Write("PFS0"u8);
            writer.Write(contents.Count);
            writer.Write(names.Length);
            writer.Write(0);

            long offset = 0;
            int nameOffset = 0;

            foreach (Content content in contents)
            {
                writer.Write(offset);
                writer.Write(content.Size);
                writer.Write(nameOffset);
                writer.Write(0);

                offset += content.Size;
                nameOffset += content.FileName.Length + 1;
            }

            writer.Write(names);
            writer.Flush();

            foreach (Content content in contents)
            {
                if (content.Data != null)
                {
                    output.Write(content.Data);
                }
                else
                {
                    Fetch(content, rightsToken, output);
                }
            }
        }

        private static void Fetch(Content content, string rightsToken, Stream output)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            for (long position = 0; position < content.Size;)
            {
                long last = Math.Min(position + PartSize, content.Size) - 1;
                byte[] part = FetchPart(content, position, last, rightsToken);

                hash.AppendData(part);
                output.Write(part);
                position += part.Length;
            }

            if (!hash.GetHashAndReset().AsSpan().SequenceEqual(content.Hash))
            {
                throw new InvalidDataException($"{content.FileName} is damaged");
            }
        }

        private static byte[] FetchPart(Content content, long first, long last, string rightsToken)
        {
            int status = 0;

            for (int attempt = 0; attempt < PartTries; attempt++)
            {
                if (attempt > 0)
                {
                    System.Threading.Thread.Sleep(2000 * attempt);
                }

                OpenPakResponse reply = OpenPakHttp.Get(ContentHost, content.Path,
                [
                    new("X-Nintendo-DenebEdgeToken", rightsToken),
                    new("Range", $"bytes={first}-{last}"),
                ]);

                status = reply.Status;

                if (status is 200 or 206 && reply.BodyBytes.Length == last - first + 1)
                {
                    return reply.BodyBytes;
                }

                if (status is >= 400 and < 500)
                {
                    break;
                }
            }

            throw new IOException($"{content.FileName} not received at {first} of {content.Size} (status {status})");
        }

        private static string FileNameOf(string name)
        {
            // The same names on every system, also when the folder is moved to another computer.
            string clean = string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? ' ' : c)).Trim(' ', '.');

            return clean.Length switch
            {
                0 => "OpenPak",
                > 80 => clean[..80].Trim(' ', '.'),
                _ => clean,
            };
        }
    }
}
