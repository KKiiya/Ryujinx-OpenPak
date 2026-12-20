using NUnit.Framework;
using Ryujinx.OpenPak.Olsc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ryujinx.Tests.Common
{
    public class OpenPakOlscTests
    {
        private static byte[] Hex(string text)
        {
            return Convert.FromHexString(text);
        }

        private static string HexString(ReadOnlySpan<byte> bytes)
        {
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private static byte[] Pattern(int length, byte seed = 0)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)(i * 31 + seed);
            }

            return data;
        }

        [Test]
        public void CmacMatchesRfc4493()
        {
            byte[] key = Hex("2b7e151628aed2a6abf7158809cf4f3c");
            Assert.AreEqual("bb1d6929e95937287fa37d129b756746", HexString(OlscCrypto.Cmac(key, [])));
            Assert.AreEqual(
                "070a16b46b4d4144f79bdd9dd04a287c",
                HexString(OlscCrypto.Cmac(key, Hex("6bc1bee22e409f96e93d7e117393172a"))));
            Assert.AreEqual(
                "dfa66747de9ae63030ca32611497c827",
                HexString(OlscCrypto.Cmac(key, Hex("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411"))));
        }

        [Test]
        public void GcmMatchesAesGcmForTwelveByteNonceAndRoundTripsSixteenByteNonce()
        {
            byte[] key = Pattern(16);
            byte[] plain = Pattern(1000, 3);
            byte[] nonce12 = Pattern(12, 7);
            byte[] nonce16 = Pattern(16, 9);

            foreach (byte[] nonce in new[] { nonce12, nonce16 })
            {
                byte[] data = (byte[])plain.Clone();
                Assert.IsTrue(OlscCrypto.GcmEncrypt(key, nonce, data, out byte[] tag));
                Assert.IsFalse(data.SequenceEqual(plain));

                byte[] copy = (byte[])data.Clone();
                Assert.IsTrue(OlscCrypto.GcmDecrypt(key, nonce, copy, tag));
                Assert.IsTrue(copy.SequenceEqual(plain));

                byte[] tampered = (byte[])data.Clone();
                tampered[10] ^= 1;
                Assert.IsFalse(OlscCrypto.GcmDecrypt(key, nonce, tampered, tag));
            }

            using AesGcm reference = new(key, 16);
            byte[] expectedCipher = new byte[plain.Length];
            byte[] expectedTag = new byte[16];
            reference.Encrypt(nonce12, plain, expectedCipher, expectedTag);

            byte[] actual = (byte[])plain.Clone();
            OlscCrypto.GcmEncrypt(key, nonce12, actual, out byte[] actualTag);
            Assert.AreEqual(Convert.ToHexString(expectedCipher), Convert.ToHexString(actual));
            Assert.AreEqual(Convert.ToHexString(expectedTag), Convert.ToHexString(actualTag));
        }

        [Test]
        public void RawDeflateRoundTrips()
        {
            byte[] data = Pattern(70000, 11);
            byte[] compressed = OlscCrypto.RawDeflate(data);
            Assert.IsTrue(compressed.Length > 0);
            byte[] inflated = OlscCrypto.RawInflate(compressed, 1 << 20);
            Assert.IsNotNull(inflated);
            Assert.IsTrue(inflated.SequenceEqual(data));
            Assert.IsNull(OlscCrypto.RawInflate(compressed, 1000));
            Assert.IsNull(OlscCrypto.RawInflate([1, 2, 3], 1000));
        }

        [Test]
        public void KeySeedPackageVerifiesAndRejectsTampering()
        {
            using RSA rsa = RSA.Create(2048);
            RSAParameters parameters = rsa.ExportParameters(false);
            byte[] bodyKey = Pattern(16, 5);
            byte[] challenge = Pattern(16, 21);
            byte[] content = new byte[0x80];
            Pattern(16, 1).CopyTo(content, 0x00);
            Pattern(16, 2).CopyTo(content, 0x10);
            Pattern(16, 3).CopyTo(content, 0x20);
            challenge.CopyTo(content, 0x30);
            content[0x40] = 1;

            byte[] signature = rsa.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            Assert.AreEqual(0x100, signature.Length);

            byte[] package = new byte[0x200];
            byte[] iv = Pattern(16, 4);
            iv.CopyTo(package, 0x10);
            byte[] body = new byte[0x180];
            signature.CopyTo(body, 0);
            content.CopyTo(body, 0x100);
            OlscCrypto.GcmEncrypt(bodyKey, iv, body, out byte[] mac);
            mac.CopyTo(package, 0x20);
            body.CopyTo(package, 0x80);

            (KeySeedPackageError error, KeySeedPackageContent opened) =
                OlscCrypto.OpenKeySeedPackage(package, bodyKey, parameters.Modulus, challenge);
            Assert.AreEqual(KeySeedPackageError.None, error);
            Assert.IsNotNull(opened);
            Assert.IsTrue(opened.KeySeed.SequenceEqual(Pattern(16, 2)));
            Assert.IsTrue(opened.InitialDataMac.SequenceEqual(Pattern(16, 3)));
            Assert.AreEqual(1, opened.IsLocal);

            byte[] wrongChallenge = Pattern(16, 99);
            Assert.AreEqual(KeySeedPackageError.Challenge,
                OlscCrypto.OpenKeySeedPackage(package, bodyKey, parameters.Modulus, wrongChallenge).Error);

            byte[] macTampered = (byte[])package.Clone();
            macTampered[0x20] ^= 1;
            Assert.AreEqual(KeySeedPackageError.Mac,
                OlscCrypto.OpenKeySeedPackage(macTampered, bodyKey, parameters.Modulus, challenge).Error);

            byte[] versionTampered = (byte[])package.Clone();
            versionTampered[0] = 0;
            versionTampered[1] = 1;
            Assert.AreEqual(KeySeedPackageError.Version,
                OlscCrypto.OpenKeySeedPackage(versionTampered, bodyKey, parameters.Modulus, challenge).Error);
        }

        private static SaveTreeDir SampleTree()
        {
            SaveTreeDir root = new();
            root.Files.Add(new("a.bin", Pattern(0x1234, 1)));
            root.Files.Add(new("empty.bin", []));
            root.Files.Add(new("large.bin", Pattern(0x4900, 2)));
            SaveTreeDir sub = new();
            sub.Files.Add(new("inner.bin", Pattern(0x55, 3)));
            root.Dirs.Add(new("sub", sub));
            root.Sort();
            return root;
        }

        private static void AssertTreesEqual(SaveTreeDir expected, SaveTreeDir actual)
        {
            Assert.AreEqual(expected.Files.Count, actual.Files.Count);
            for (int i = 0; i < expected.Files.Count; i++)
            {
                Assert.AreEqual(expected.Files[i].Key, actual.Files[i].Key);
                Assert.IsTrue(expected.Files[i].Value.SequenceEqual(actual.Files[i].Value));
            }

            Assert.AreEqual(expected.Dirs.Count, actual.Dirs.Count);
            for (int i = 0; i < expected.Dirs.Count; i++)
            {
                Assert.AreEqual(expected.Dirs[i].Key, actual.Dirs[i].Key);
                AssertTreesEqual(expected.Dirs[i].Value, actual.Dirs[i].Value);
            }
        }

        private static ExportedSaveImage ExportSample(out SaveTreeDir tree, SaveGeometry? geometry = null)
        {
            tree = SampleTree();
            SaveGeometry shape = geometry ?? new SaveGeometry
            {
                DataSize = 0x40000,
                JournalSize = 0x40000,
                SaveDataType = 1,
            };
            ExportedSaveImage image = OlscSaveImage.ExportSaveImage(tree, shape);
            Assert.IsNotNull(image);
            return image;
        }

        [Test]
        public void SaveImageRoundTripsAndIsDeterministic()
        {
            SaveGeometry geometry = new()
            {
                DataSize = 0x40000,
                JournalSize = 0x40000,
                SaveDataType = 1,
            };
            ExportedSaveImage first = ExportSample(out SaveTreeDir tree, geometry);
            ExportedSaveImage second = OlscSaveImage.ExportSaveImage(SampleTree(), geometry);
            Assert.IsTrue(first.Stream.SequenceEqual(second.Stream));
            Assert.IsTrue(first.Parameters.IntegritySeed.SequenceEqual(second.Parameters.IntegritySeed));
            Assert.AreEqual(0x20, first.Parameters.IntegritySeed.Length);

            Assert.IsTrue(OlscSaveImage.ImportSaveImage(first.Stream, geometry, out SaveTreeDir imported, out byte[] thumbnail));
            Assert.IsNotNull(thumbnail);
            Assert.AreEqual(OlscSaveImage.ThumbnailSize, thumbnail.Length);
            Assert.IsTrue(thumbnail.All(b => b == 0));
            imported.Sort();
            AssertTreesEqual(tree, imported);

            byte[] corrupt = (byte[])first.Stream.Clone();
            corrupt[OlscSaveImage.ThumbnailSize] ^= 1;
            Assert.IsFalse(OlscSaveImage.ImportSaveImage(corrupt, geometry, out _, out _));

            byte[] truncated = first.Stream[..(first.Stream.Length - 16)];
            Assert.IsFalse(OlscSaveImage.ImportSaveImage(truncated, geometry, out _, out _));
        }

        [Test]
        public void ArchiveWriterReaderRoundTrips()
        {
            ExportedSaveImage image = ExportSample(out _);
            byte[] extra = new byte[0x200];
            extra[0x20] = 1;
            ArchiveSource source = new()
            {
                Stream = image.Stream,
                ExtraData = extra,
                IntegritySeed = image.Parameters.IntegritySeed,
            };
            byte[] streamKey = Pattern(16, 31);
            byte[] macKey = Pattern(16, 41);

            ArchiveWriter writer = new(source, streamKey, macKey);
            Assert.IsTrue(writer.SetDivisionCount(3));
            writer.SetAad(OlscTransferArchive.MakeAad(0x1122334455667788, 0x99));
            List<ushort> ids = writer.ChunkIds();
            CollectionAssert.AreEqual(new ushort[] { 0x1000, 0x1001, 0x1002, 0 }, ids);

            Dictionary<ushort, byte[]> chunks = [];
            foreach (ushort id in ids)
            {
                byte[] chunk = writer.Chunk(id);
                Assert.IsNotNull(chunk);
                chunks[id] = (byte[])chunk.Clone();
            }

            Assert.AreEqual(OlscTransferArchive.MetaChunkSize, chunks[0].Length);
            byte[] mac = writer.InitialDataMac();
            Assert.AreEqual(16, mac.Length);

            ArchiveReader reader = new();
            Assert.AreEqual(ArchiveReader.Error.None, reader.Open(chunks[0], streamKey, macKey, mac));
            Assert.AreEqual(3, reader.ChunkIds().Count);
            CollectionAssert.AreEqual(ids.Take(3).ToList(), reader.ChunkIds());
            Assert.AreEqual(ArchiveReader.Error.None, reader.Push(0x1001, chunks[0x1001]));
            Assert.IsFalse(reader.Complete());
            Assert.AreEqual(ArchiveReader.Error.None, reader.Push(0x1000, chunks[0x1000]));
            Assert.AreEqual(ArchiveReader.Error.None, reader.Push(0x1002, chunks[0x1002]));
            Assert.IsTrue(reader.Complete());
            Assert.IsTrue(reader.Stream().SequenceEqual(image.Stream));

            ArchiveReader wrongMac = new();
            Assert.AreEqual(ArchiveReader.Error.Mac, wrongMac.Open(chunks[0], streamKey, macKey, Pattern(16, 55)));

            byte[] tamperedMeta = (byte[])chunks[0].Clone();
            tamperedMeta[0x30] ^= 1;
            ArchiveReader badMeta = new();
            Assert.AreEqual(ArchiveReader.Error.Meta, badMeta.Open(tamperedMeta, streamKey, macKey, mac));

            byte[] tamperedChunk = (byte[])chunks[0x1000].Clone();
            tamperedChunk[0x25] ^= 1;
            ArchiveReader badChunk = new();
            Assert.AreEqual(ArchiveReader.Error.None, badChunk.Open(chunks[0], streamKey, macKey, mac));
            Assert.AreEqual(ArchiveReader.Error.Chunk, badChunk.Push(0x1000, tamperedChunk));
        }

        [Test]
        public void ArchiveDiffUploadSkipsUnchangedChunksAndReconstructs()
        {
            ExportedSaveImage originImage = ExportSample(out _);
            byte[] extra = new byte[0x200];
            extra[0x20] = 1;
            byte[] streamKey = Pattern(16, 61);
            byte[] macKey = Pattern(16, 71);
            ArchiveWriter originWriter = new(new ArchiveSource
            {
                Stream = originImage.Stream,
                ExtraData = extra,
                IntegritySeed = originImage.Parameters.IntegritySeed,
            }, streamKey, macKey);
            originWriter.SetDivisionCount(3);
            byte[] aad = OlscTransferArchive.MakeAad(1, 2);
            originWriter.SetAad(aad);
            Dictionary<ushort, byte[]> originChunks = [];
            foreach (ushort id in originWriter.ChunkIds())
            {
                originChunks[id] = originWriter.Chunk(id);
            }

            ArchiveReader originReader = new();
            Assert.AreEqual(ArchiveReader.Error.None, originReader.Open(originChunks[0], streamKey, macKey, null));
            InitialDataContent baseContent = originReader.Content;

            // Same data: every data chunk is unchanged, only the meta chunk is sent.
            ArchiveWriter sameWriter = new(new ArchiveSource
            {
                Stream = originImage.Stream,
                ExtraData = extra,
                IntegritySeed = originImage.Parameters.IntegritySeed,
            }, streamKey, macKey);
            Assert.IsTrue(sameWriter.SetBase(baseContent));
            CollectionAssert.AreEqual(new ushort[] { 0 }, sameWriter.ChunkIds());

            // Change bytes near the end only: at least one data chunk changes.
            SaveTreeDir changedTree = SampleTree();
            byte[] changedFile = (byte[])changedTree.Files.First(f => f.Key == "large.bin").Value.Clone();
            changedFile[^1] ^= 0x5a;
            changedTree.Files[2] = new("large.bin", changedFile);
            ExportedSaveImage changedImage = OlscSaveImage.ExportSaveImage(changedTree,
                new SaveGeometry { DataSize = 0x40000, JournalSize = 0x40000, SaveDataType = 1 });
            ArchiveWriter diffWriter = new(new ArchiveSource
            {
                Stream = changedImage.Stream,
                ExtraData = extra,
                IntegritySeed = changedImage.Parameters.IntegritySeed,
            }, streamKey, macKey);
            Assert.IsTrue(diffWriter.SetBase(baseContent));
            List<ushort> diffIds = diffWriter.ChunkIds();
            Assert.IsTrue(diffIds.Count < 4);
            Assert.Contains((ushort)0, diffIds);

            Dictionary<ushort, byte[]> sent = [];
            foreach (ushort id in diffIds)
            {
                sent[id] = diffWriter.Chunk(id);
            }

            byte[] diffMac = diffWriter.InitialDataMac();
            ArchiveReader diffReader = new();
            Assert.AreEqual(ArchiveReader.Error.None, diffReader.Open(sent[0], streamKey, macKey, diffMac));
            for (int n = 0; n < 3; n++)
            {
                ushort id = (ushort)(0x1000 + n);
                Assert.AreEqual(ArchiveReader.Error.None,
                    diffReader.Push(id, sent.TryGetValue(id, out byte[] chunk) ? chunk : originChunks[id]));
            }

            Assert.IsTrue(diffReader.Complete());
            Assert.IsTrue(diffReader.Stream().SequenceEqual(changedImage.Stream));
        }

        [Test]
        public void ModelsParseArchiveListAndPackRecords()
        {
            byte[] digest = new byte[32];
            digest[0] = 0x88;
            digest[1] = 0x77;
            string digestText = OlscModels.Base64Url(digest);
            Assert.AreEqual(43, digestText.Length);
            Assert.IsTrue(OlscModels.FromBase64Url(digestText).SequenceEqual(digest));
            Assert.IsNull(OlscModels.FromBase64Url("bad!"));

            string json = "{\"save_data_archives\":[{" +
                "\"id\":\"123\",\"nsa_id\":\"0123456789abcdef\",\"application_id\":\"0100c2500fc20000\"," +
                "\"device_id\":\"dev\",\"datatype\":1,\"data_size\":4096,\"status\":\"fixed\",\"device_serial\":\"ser\"," +
                "\"num_of_partitions\":3,\"launch_required_version\":12,\"series_id\":99," +
                "\"encoded_digest\":\"" + digestText + "\",\"saved_at_as_unixtime\":1000," +
                "\"desc\":null,\"previous_save_data_archive_id\":null,\"finished_at_as_unixtime\":1001}]}";

            List<ArchiveInfo> list = OlscModels.ParseArchiveList(json);
            Assert.IsNotNull(list);
            Assert.AreEqual(1, list.Count);
            ArchiveInfo archive = list[0];
            Assert.AreEqual(123UL, archive.Id);
            Assert.AreEqual(0x0123456789abcdefUL, archive.NsaId);
            Assert.AreEqual(0x0100c2500fc20000UL, archive.ApplicationId);
            Assert.AreEqual(1, archive.Datatype);
            Assert.AreEqual(4096UL, archive.DataSize);
            Assert.AreEqual(3u, archive.NumOfPartitions);
            Assert.AreEqual(12u, archive.LaunchRequiredVersion);
            Assert.AreEqual(99UL, archive.SeriesId);
            Assert.AreEqual(0x7788UL, archive.CommitId);
            Assert.AreEqual(1000UL, archive.SavedAt);
            Assert.AreEqual(1001UL, archive.FinishedAt);

            byte[] dataInfo = OlscModels.PackDataInfo(archive);
            Assert.AreEqual(0x38, dataInfo.Length);
            Assert.AreEqual(123UL, BitConverter.ToUInt64(dataInfo, 0));
            Assert.AreEqual(0x0100c2500fc20000UL, BitConverter.ToUInt64(dataInfo, 8));
            Assert.AreEqual(0, dataInfo[0x10]);
            Assert.AreEqual(4096UL, BitConverter.ToUInt64(dataInfo, 0x18));
            Assert.AreEqual(1000UL, BitConverter.ToUInt64(dataInfo, 0x20));
            Assert.AreEqual(1001UL, BitConverter.ToUInt64(dataInfo, 0x28));

            archive.Desc = "island";
            byte[] backup = OlscModels.PackBackupInfo(archive);
            Assert.AreEqual(0x410, backup.Length);
            Assert.AreEqual(123UL, BitConverter.ToUInt64(backup, 0));
            Assert.AreEqual(1001UL, BitConverter.ToUInt64(backup, 8));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("island"), backup.Skip(0x10).Take(6).ToArray());

            Assert.IsNull(OlscModels.ParseArchiveList(json.Replace("\"status\":\"fixed\",", "")));
            Assert.IsNull(OlscModels.ParseArchiveList(json.Replace("\"fixed\"", "\"bogus\"")));
            Assert.IsNull(OlscModels.ParseArchiveList(json.Replace(digestText, "short")));
            Assert.IsNull(OlscModels.ParseArchiveList("not json"));
            Assert.IsNull(OlscModels.ParseArchiveRecordForDeviceBackup("{}"));
        }

        [Test]
        public void BackupPermissionsFilterAndNewness()
        {
            string permissionsJson = "{\"permissions\":[{" +
                "\"id\":1,\"save_data_archive_id\":500,\"nsa_id\":\"0123456789abcdef\"," +
                "\"application_id\":\"01006f8002326000\",\"created_at_as_unixtime\":1234}]}";
            List<BackupPermission> permissions = OlscModels.ParseBackupPermissions(permissionsJson);
            Assert.IsNotNull(permissions);
            Assert.AreEqual(1, permissions.Count);
            Assert.AreEqual(500UL, permissions[0].ArchiveId);
            Assert.IsNull(OlscModels.ParseBackupPermissions("{\"permissions\":[{}]}"));
            Assert.IsNull(OlscModels.ParseBackupPermissions("{}"));

            ArchiveInfo allowed = new()
            {
                Id = 500,
                NsaId = 0x0123456789abcdef,
                ApplicationId = 0x01006f8002326000,
                Datatype = 3,
                Status = 0,
            };
            ArchiveInfo wrongNsa = new()
            {
                Id = 501,
                NsaId = 5,
                ApplicationId = 0x01006f8002326000,
                Datatype = 3,
                Status = 0,
            };
            List<ArchiveInfo> filtered = OlscModels.DownloadableBackups(
                [allowed, wrongNsa], permissions, allowed.ApplicationId, allowed.NsaId);
            Assert.AreEqual(1, filtered.Count);
            Assert.AreEqual(500UL, filtered[0].Id);

            SeriesInfo synced = new() { SeriesId = 7, CommitId = 9 };
            ArchiveInfo cloud = new() { SeriesId = 7, CommitId = 9, SavedAt = 10, Status = 0 };
            Assert.AreEqual(0, OlscModels.Newness(synced, 9, cloud));
            Assert.AreEqual(2, OlscModels.Newness(synced, 8, cloud));
            Assert.AreEqual(3, OlscModels.Newness(null, 9, cloud));
            SeriesInfo older = new() { SeriesId = 7, CommitId = 8 };
            Assert.AreEqual(1, OlscModels.Newness(older, 8, cloud));
            cloud.CommitId = 10;
            Assert.AreEqual(1, OlscModels.Newness(synced, 9, cloud));
            Assert.AreEqual(3, OlscModels.Newness(synced, 8, cloud));
            cloud.SeriesId = 8;
            Assert.AreEqual(3, OlscModels.Newness(synced, 9, cloud));
            Assert.AreEqual(2, OlscModels.Newness(null, 9, null));
            Assert.AreEqual(3, OlscModels.Newness(null, null, null));

            ArchiveInfo remote = new() { Id = 1, SeriesId = 7, CommitId = 9, SavedAt = 10, Status = 0 };
            Assert.IsTrue(OlscModels.ShouldRestoreOnLaunch(null, null, remote));
            Assert.IsTrue(OlscModels.ShouldRestoreOnLaunch(null, 5, remote));
            Assert.IsTrue(OlscModels.ShouldRestoreOnLaunch(older, 8, remote));
            Assert.IsFalse(OlscModels.ShouldRestoreOnLaunch(synced, 9, remote));
            Assert.IsFalse(OlscModels.ShouldRestoreOnLaunch(synced, 8, remote));
            Assert.IsFalse(OlscModels.ShouldRestoreOnLaunch(synced, 9, null));
            remote.SeriesId = 8;
            Assert.IsFalse(OlscModels.ShouldRestoreOnLaunch(synced, 8, remote));
        }

        [Test]
        public void DaemonSettingsPersist()
        {
            string dir = Path.Combine(Path.GetTempPath(), "opsc_" + Path.GetRandomFileName());
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "olsc-settings.json");
            try
            {
                DaemonSettings settings = new(file);
                Assert.IsTrue(settings.GlobalAutoUpload("uid1"));
                Assert.IsFalse(settings.GlobalAutoDownload("uid1"));
                Assert.IsNull(settings.Backup("uid1", 0x100));
                Assert.IsTrue(settings.ApplicationAutoTransfer("uid1", 0x100));

                settings.SetBackup("uid1", 0x100, true);
                Assert.IsTrue(settings.SetBackupCustomData("uid1", 0x100, "island"));
                Assert.IsFalse(settings.SetBackupCustomData("uid1", 0x100, new string('x', 0x400)));
                settings.SetBackup("uid1", 0x200, false);
                settings.SetGlobalAutoDownload("uid1", true);
                settings.SetApplicationAutoTransfer("uid1", 0x100, false);
                settings.SetSeries("uid1", 0x100, new SeriesInfo { SeriesId = 55, CommitId = 66 });
                settings.SetLastError("uid1", 0x100, new LastTransferError { TaskType = 2, Time = 777, Result = (2001 << 9) | 179 });

                DaemonSettings reloaded = new(file);
                Assert.IsTrue(reloaded.GlobalAutoUpload("uid1"));
                Assert.IsTrue(reloaded.GlobalAutoDownload("uid1"));
                BackupSetting backup = reloaded.Backup("uid1", 0x100);
                Assert.IsNotNull(backup);
                Assert.IsTrue(backup.Enabled);
                Assert.AreEqual("island", backup.Desc);
                Assert.IsFalse(reloaded.Backup("uid1", 0x200).Enabled);
                Assert.IsFalse(reloaded.ApplicationAutoTransfer("uid1", 0x100));
                Assert.IsTrue(reloaded.ApplicationAutoTransfer("uid1", 0x300));
                SeriesInfo? series = reloaded.Series("uid1", 0x100);
                Assert.IsTrue(series.HasValue);
                Assert.AreEqual(55UL, series.Value.SeriesId);
                Assert.AreEqual(66UL, series.Value.CommitId);
                LastTransferError error = reloaded.LastErrorOf("uid1", 0x100);
                Assert.IsNotNull(error);
                Assert.AreEqual((byte)2, error.TaskType);
                Assert.AreEqual(777L, error.Time);
                reloaded.RemoveLastError("uid1", 0x100);
                Assert.IsNull(reloaded.LastErrorOf("uid1", 0x100));
                reloaded.RemoveBackup("uid1", 0x100);
                Assert.IsNull(reloaded.Backup("uid1", 0x100));
                Assert.AreEqual(0, reloaded.EnabledBackups("uid1").Count);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Test]
        public void ArchiveCachePersistsAndRefreshes()
        {
            string dir = Path.Combine(Path.GetTempPath(), "opac_" + Path.GetRandomFileName());
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "olsc-archives.json");
            try
            {
                ArchiveCache cache = new();
                cache.SetStore(file);
                Assert.IsNull(cache.Get("uid1"));
                List<ArchiveInfo> list = [new ArchiveInfo { Id = 1, ApplicationId = 2, DataSize = 3, SavedAt = 4 }];
                int calls = 0;
                cache.Fetcher = (uid, datatype) =>
                {
                    calls++;
                    return datatype == 0 ? list : null;
                };
                Assert.IsTrue(cache.RefreshNow("uid1"));
                Assert.AreEqual(1, calls);
                Assert.IsNotNull(cache.Get("uid1"));
                Assert.IsNull(cache.Get("uid1", 3));
                Assert.IsFalse(cache.RefreshNow("uid1", 3));
                Assert.IsTrue(File.Exists(file));

                ArchiveCache reloaded = new();
                reloaded.SetStore(file);
                List<ArchiveInfo> stored = reloaded.Get("uid1");
                Assert.IsNotNull(stored);
                Assert.AreEqual(1, stored.Count);
                Assert.AreEqual(1UL, stored[0].Id);
                Assert.AreEqual(4UL, stored[0].SavedAt);
                Assert.IsFalse(reloaded.RefreshNow("uid1"));
                Assert.AreEqual(1UL, reloaded.Get("uid1")[0].Id);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
