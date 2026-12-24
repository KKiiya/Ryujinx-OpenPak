using LibHac.Common;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using LibHac.Ns;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using Ryujinx.Common;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.Graphics.Gpu;
using Ryujinx.HLE.HOS.SystemState;
using Ryujinx.HLE.Loaders.Executables;
using Ryujinx.HLE.Loaders.Processes.Extensions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Path = System.IO.Path;

namespace Ryujinx.HLE.Loaders.Processes
{
    public class ProcessLoader
    {
        private readonly Switch _device;

        private readonly ConcurrentDictionary<ulong, ProcessResult> _processesByPid;

        private ulong _latestPid;

        // [OpenPak, HOME Menu work] The system applet that started the active application: it
        // becomes the active program again when that application ends.
        private ulong _fallbackPid;

        // [OpenPak] Presence and friend listing need the application's NACP presence group,
        // which can differ from its title id (Splatoon 2 shares one group across regions).
        private static void SetCurrentApplication(ProcessResult processResult)
        {
            SetCurrentApplication(
                processResult?.ProgramIdText,
                processResult?.ApplicationControlProperties.PresenceGroupId ?? 0);
        }

        private static void SetCurrentApplication(string titleId, ulong presenceGroupId)
        {
            OpenPakFriends.CurrentPresenceGroupId = presenceGroupId;
            TitleIDs.CurrentApplication.Value = titleId;
        }

        public void SetFallback(ulong pid)
        {
            lock (_pidLock)
            {
                _fallbackPid = pid;
            }
        }

        public void SetActive(ulong pid)
        {
            lock (_pidLock)
            {
                if (_processesByPid.TryGetValue(pid, out ProcessResult process))
                {
                    AppletExitRequested = false;
                    _latestPid = pid;

                    SetCurrentApplication(process);
                }
            }
        }

        private readonly object _pidLock = new();

        // [OpenPak] A standalone applet (e.g. Mii editor) requested to exit and return to the
        // home menu (ExitProcessAndReturn). Since the home menu isn't emulated, this signals the
        // host to stop emulation instead of leaving the guest asleep forever at 0 FPS.
        public bool AppletExitRequested { get; set; }

#nullable enable
        public ProcessResult? ActiveApplication
        {
            get
            {
                lock (_pidLock)
                {
                    // [OpenPak] Applet requested exit -> treat as no active application so the
                    // host loop stops emulation and returns to the launcher.
                    if (AppletExitRequested)
                    {
                        return null;
                    }

                    // [OpenPak, HOME Menu work] The game started from the HOME Menu is over: the
                    // HOME Menu is the active program again, the emulation goes on.
                    if (_fallbackPid != 0 && _latestPid != _fallbackPid &&
                        _processesByPid.TryGetValue(_fallbackPid, out ProcessResult? fallback) &&
                        (_latestPid == 0 ||
                         !_device.System.KernelContext.Processes.TryGetValue(_latestPid, out HOS.Kernel.Process.KProcess? latest) ||
                         latest.State is HOS.Kernel.Process.ProcessState.Exited or HOS.Kernel.Process.ProcessState.Exiting))
                    {
                        _processesByPid.TryRemove(_latestPid, out _);
                        _latestPid = _fallbackPid;
                        SetCurrentApplication(fallback);
                    }

                    // Check if _latestPid is still valid
                    if (_latestPid == 0)
                    {
                        return null;
                    }

                    // Verify process still exists in kernel (authoritative source)
                    if (!_device.System.KernelContext.Processes.TryGetValue(_latestPid, out HOS.Kernel.Process.KProcess? kernelProcess))
                    {
                        // Process no longer exists in kernel, clear stale state
                        Logger.Warning?.Print(LogClass.Loader,
                            $"ActiveApplication PID {_latestPid} no longer exists in kernel, clearing stale state");

                        _processesByPid.TryRemove(_latestPid, out _);
                        _latestPid = 0;
                        SetCurrentApplication(null, 0);

                        return null;
                    }

                    // Verify process still exists in ProcessLoader's dictionary
                    if (_processesByPid.TryGetValue(_latestPid, out ProcessResult? processResult))
                    {
                        // Additional check: verify process state
                        if (kernelProcess.State == HOS.Kernel.Process.ProcessState.Exited ||
                            kernelProcess.State == HOS.Kernel.Process.ProcessState.Exiting)
                        {
                            Logger.Warning?.Print(LogClass.Loader,
                                $"ActiveApplication PID {_latestPid} is in state {kernelProcess.State}, clearing");

                            _processesByPid.TryRemove(_latestPid, out _);
                            _latestPid = 0;
                            SetCurrentApplication(null, 0);

                            return null;
                        }

                        return processResult;
                    }

                    // Fallback: clear stale PID if not in our dictionary
                    Logger.Warning?.Print(LogClass.Loader,
                        $"ActiveApplication PID {_latestPid} not in ProcessLoader dictionary, clearing");
                    _latestPid = 0;
                    return null;
                }
            }
        }
#nullable disable

        public ProcessLoader(Switch device)
        {
            _device = device;
            _processesByPid = new ConcurrentDictionary<ulong, ProcessResult>();
        }

        public bool TryGetProcess(ulong pid, out ProcessResult process)
        {
            return _processesByPid.TryGetValue(pid, out process);
        }

        public ProcessResult GetProcess(ulong pid)
        {
            if (_processesByPid.TryGetValue(pid, out ProcessResult process))
            {
                return process;
            }

            Logger.Warning?.Print(LogClass.Loader, $"Process metadata for pid {pid} was not found. Falling back to active application metadata.");

            return ActiveApplication;
        }

        public bool LoadXci(string path, ulong applicationId)
        {
            FileStream stream = new(path, FileMode.Open, FileAccess.Read);
            Xci xci = new(_device.Configuration.VirtualFileSystem.KeySet, stream.AsStorage());

            if (!xci.HasPartition(XciPartitionType.Secure))
            {
                Logger.Error?.Print(LogClass.Loader, "Unable to load XCI: Could not find XCI Secure partition");

                return false;
            }

            (bool success, ProcessResult processResult) = xci.OpenPartition(XciPartitionType.Secure).TryLoad(_device, path, applicationId, out string errorMessage);

            if (!success)
            {
                Logger.Error?.Print(LogClass.Loader, errorMessage, nameof(PartitionFileSystemExtensions.TryLoad));

                return false;
            }

            if (processResult.ProcessId != 0 && _processesByPid.TryAdd(processResult.ProcessId, processResult))
            {
                if (processResult.Start(_device))
                {
                    AppletExitRequested = false;
                    _latestPid = processResult.ProcessId;

                    SetCurrentApplication(processResult);

                    return true;
                }
            }

            return false;
        }

        public bool LoadNsp(string path, ulong applicationId)
        {
            FileStream file = new(path, FileMode.Open, FileAccess.Read);
            PartitionFileSystem partitionFileSystem = new();
            partitionFileSystem.Initialize(file.AsStorage()).ThrowIfFailure();

            (bool success, ProcessResult processResult) = partitionFileSystem.TryLoad(_device, path, applicationId, out string errorMessage);

            if (processResult.ProcessId == 0)
            {
                // This is not a normal NSP, it's actually a ExeFS as a NSP
                processResult = partitionFileSystem.Load(_device, new BlitStruct<ApplicationControlProperty>(1), partitionFileSystem.GetNpdm(), 0, true);
            }

            if (processResult.ProcessId != 0 && _processesByPid.TryAdd(processResult.ProcessId, processResult))
            {
                if (processResult.Start(_device))
                {
                    AppletExitRequested = false;
                    _latestPid = processResult.ProcessId;

                    SetCurrentApplication(processResult);

                    return true;
                }
            }

            if (!success)
            {
                Logger.Error?.Print(LogClass.Loader, errorMessage, nameof(PartitionFileSystemExtensions.TryLoad));
            }

            return false;
        }

        public bool LoadNca(string path, BlitStruct<ApplicationControlProperty>? customNacpData = null)
        {
            FileStream file = new(path, FileMode.Open, FileAccess.Read);
            Nca nca = new(_device.Configuration.VirtualFileSystem.KeySet, file.AsStorage(false));

            ProcessResult processResult = nca.Load(_device, null, null, customNacpData);

            if (processResult.ProcessId != 0 && _processesByPid.TryAdd(processResult.ProcessId, processResult))
            {
                if (processResult.Start(_device))
                {
                    // NOTE: Check if process is SystemApplicationId or ApplicationId
                    if (processResult.ProgramId > 0x01000000000007FF)
                    {
                        AppletExitRequested = false;
                        _latestPid = processResult.ProcessId;

                        SetCurrentApplication(processResult);
                    }

                    return true;
                }
            }

            return false;
        }

        // [OpenPak, HOME Menu work] A library applet started by a running system applet: a
        // process next to the active one, which stays the active one.
        public ulong LoadApplet(string path, System.Action<ulong> beforeStart, string homebrewArguments = null)
        {
            if (Path.GetExtension(path).Equals(".nro", StringComparison.OrdinalIgnoreCase))
            {
                return LoadHomebrewApplet(path, beforeStart, homebrewArguments);
            }

            FileStream file = new(path, FileMode.Open, FileAccess.Read);
            Nca nca = new(_device.Configuration.VirtualFileSystem.KeySet, file.AsStorage(false));

            ProcessResult processResult = nca.Load(_device, null, null);

            if (processResult.ProcessId != 0 && _processesByPid.TryAdd(processResult.ProcessId, processResult))
            {
                beforeStart?.Invoke(processResult.ProcessId);

                if (processResult.Start(_device))
                {
                    return processResult.ProcessId;
                }

                _processesByPid.TryRemove(processResult.ProcessId, out _);
            }

            return 0;
        }

        // [OpenPak] A homebrew program (.nro) started next to the HOME Menu, in the place of
        // one of its applets (the homebrew menu in the place of the album).
        private ulong LoadHomebrewApplet(string path, System.Action<ulong> beforeStart, string arguments)
        {
            BlitStruct<ApplicationControlProperty> nacpData = new(1);
            IFileSystem dummyExeFs = null;

            // [OpenPak] Load the NRO from a memory snapshot so no host file handle stays open on
            // the executable. Homebrew updaters replace the running NRO on the SD card, which
            // Windows refuses while the loader still holds the file open.
            byte[] nroBytes = File.ReadAllBytes(path);
            using MemoryStorage nroStorage = new(nroBytes);
            NroExecutable nro = new(nroStorage);
            Stream romfsStream = null;

            IStorage romFsStorage = nro.OpenNroAssetSection(LibHac.Tools.Ro.NroAssetType.RomFs, false);
            romFsStorage.GetSize(out long romFsSize).ThrowIfFailure();

            if (romFsSize != 0)
            {
                byte[] romFsBytes = new byte[romFsSize];
                romFsStorage.Read(0, romFsBytes).ThrowIfFailure();
                romfsStream = new MemoryStream(romFsBytes, writable: false);
            }

            IStorage nacpStorage = nro.OpenNroAssetSection(LibHac.Tools.Ro.NroAssetType.Nacp, false);
            nacpStorage.GetSize(out long nacpSize).ThrowIfFailure();

            if (nacpSize != 0)
            {
                nacpStorage.Read(0, nacpData.ByteSpan);
            }

            // The description every homebrew runs under, with the 39-bit address space the
            // homebrew loader has on a console (the default one, 36-bit, has no room for the
            // memory regions of a large homebrew).
            byte[] npdm = Ryujinx.Common.EmbeddedResources.Read("Ryujinx.HLE/Homebrew.npdm");

            npdm[0x0C] = (byte)((npdm[0x0C] & ~0x0E) | (3 << 1));

            // Its memory comes from the pool of applications (bits 2 to 5 of the flags of the
            // access control data name the pool; the description names a smaller one).
            int acid = BitConverter.ToInt32(npdm, 0x78);

            Logger.Info?.Print(LogClass.Loader, $"Homebrew description: memory pool {(npdm[acid + 0x20C] >> 2) & 0xF} -> 0 (applications)");

            npdm[acid + 0x20C] = (byte)(npdm[acid + 0x20C] & ~0x3C);

            LibHac.Loader.MetaLoader meta = new();

            meta.Load(npdm).ThrowIfFailure();

            ProcessResult processResult = ProcessLoaderHelper.LoadNsos(_device,
                                                                       _device.System.KernelContext,
                                                                       meta,
                                                                       nacpData,
                                                                       diskCacheEnabled: false,
                                                                       diskCacheSelector: null,
                                                                       allowCodeMemoryForJit: true,
                                                                       Path.GetFileNameWithoutExtension(path),
                                                                       0x010000000000100D,
                                                                       0,
                                                                       null,
                                                                       nro);

            if (processResult.ProcessId != 0 && _processesByPid.TryAdd(processResult.ProcessId, processResult))
            {
                if (romfsStream != null)
                {
                    _device.Configuration.VirtualFileSystem.SetRomFs(processResult.ProcessId, romfsStream);
                }

                beforeStart?.Invoke(processResult.ProcessId);

                // Started the way the homebrew loader does it (see KProcess.HomebrewArguments).
                _device.System.KernelContext.Processes[processResult.ProcessId].HomebrewArguments = arguments ?? string.Empty;

                if (processResult.Start(_device))
                {
                    return processResult.ProcessId;
                }

                _processesByPid.TryRemove(processResult.ProcessId, out _);
            }

            return 0;
        }

        public bool LoadUnpackedNca(string exeFsDirPath, string romFsPath = null)
        {
            ProcessResult processResult = new LocalFileSystem(exeFsDirPath).Load(_device, romFsPath);
            
            if (processResult.ProcessId != 0 && _processesByPid.TryAdd(processResult.ProcessId, processResult))
            {
                if (processResult.Start(_device))
                {
                    AppletExitRequested = false;
                    _latestPid = processResult.ProcessId;

                    SetCurrentApplication(processResult);

                    return true;
                }
            }

            return false;
        }

        public bool LoadNxo(string path)
        {
            BlitStruct<ApplicationControlProperty> nacpData = new(1);
            IFileSystem dummyExeFs = null;
            Stream romfsStream = null;

            string programName = string.Empty;
            ulong programId = 0000000000000000;

            // Load executable.
            IExecutable executable;

            if (Path.GetExtension(path).Equals(".nro", StringComparison.OrdinalIgnoreCase))
            {
                // [OpenPak] Memory snapshot so the NRO file is not held open on the host.
                byte[] nroBytes = File.ReadAllBytes(path);
                using MemoryStorage nroStorage = new(nroBytes);
                NroExecutable nro = new(nroStorage);

                executable = nro;

                // Open RomFS if exists.
                IStorage romFsStorage = nro.OpenNroAssetSection(LibHac.Tools.Ro.NroAssetType.RomFs, false);
                romFsStorage.GetSize(out long romFsSize).ThrowIfFailure();
                if (romFsSize != 0)
                {
                    byte[] romFsBytes = new byte[romFsSize];
                    romFsStorage.Read(0, romFsBytes).ThrowIfFailure();
                    romfsStream = new MemoryStream(romFsBytes, writable: false);
                }

                // Load Nacp if exists.
                IStorage nacpStorage = nro.OpenNroAssetSection(LibHac.Tools.Ro.NroAssetType.Nacp, false);
                nacpStorage.GetSize(out long nacpSize).ThrowIfFailure();
                if (nacpSize != 0)
                {
                    nacpStorage.Read(0, nacpData.ByteSpan);

                    programName = nacpData.Value.Title[(int)_device.System.State.DesiredTitleLanguage].NameString.ToString();

                    if ("Switch Verification" ==
                        nacpData.Value.Title[(int)TitleLanguage.AmericanEnglish].NameString.ToString())
                        throw new InvalidOperationException();

                    if (string.IsNullOrWhiteSpace(programName))
                    {
                        foreach (ApplicationControlProperty.ApplicationTitle nacpTitles in nacpData.Value.Title)
                        {
                            if (nacpTitles.Name[0] != 0)
                                continue;

                            programName = nacpTitles.NameString.ToString();
                        }
                    }

                    if (nacpData.Value.PresenceGroupId != 0)
                    {
                        programId = nacpData.Value.PresenceGroupId;
                        SetCurrentApplication(programId.ToString("X16"), nacpData.Value.PresenceGroupId);
                    }
                    else if (nacpData.Value.SaveDataOwnerId != 0)
                    {
                        programId = nacpData.Value.SaveDataOwnerId;
                        SetCurrentApplication(programId.ToString("X16"), nacpData.Value.PresenceGroupId);
                    }
                    else if (nacpData.Value.AddOnContentBaseId != 0)
                    {
                        programId = nacpData.Value.AddOnContentBaseId - 0x1000;
                        SetCurrentApplication(programId.ToString("X16"), nacpData.Value.PresenceGroupId);
                    }
                }

                // TODO: Add icon maybe ?
            }
            else
            {
                programName = Path.GetFileNameWithoutExtension(path);

                executable = new NsoExecutable(new LocalStorage(path, FileAccess.Read), programName);
            }

            // Explicitly null TitleId to disable the shader cache.
            GraphicsConfig.TitleId = null;
            _device.Gpu.HostInitalized.Set();

            ProcessResult processResult = ProcessLoaderHelper.LoadNsos(_device,
                                                                       _device.System.KernelContext,
                                                                       dummyExeFs.GetNpdm(),
                                                                       nacpData,
                                                                       diskCacheEnabled: false,
                                                                       diskCacheSelector: null,
                                                                       allowCodeMemoryForJit: true,
                                                                       programName,
                                                                       programId,
                                                                       0,
                                                                       null,
                                                                       executable);

            // Make sure the process id is valid.
            if (processResult.ProcessId != 0)
            {
                // Load RomFS.
                if (romfsStream != null)
                {
                    _device.Configuration.VirtualFileSystem.SetRomFs(processResult.ProcessId, romfsStream);
                }

                // Start process.
                if (_processesByPid.TryAdd(processResult.ProcessId, processResult))
                {
                    if (processResult.Start(_device))
                    {
                        AppletExitRequested = false;
                        _latestPid = processResult.ProcessId;

                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Clears a specific process from the ProcessLoader's tracking.
        /// This should be called when a process exits or is terminated.
        /// </summary>
        /// <param name="pid">The process ID to clear</param>
        public void ClearProcess(ulong pid)
        {
            _device.System.LibHacHorizonManager.RemoveProcessClient(pid);

            lock (_pidLock)
            {
                if (_processesByPid.TryRemove(pid, out _))
                {
                    if (_latestPid == pid && _fallbackPid != 0 && _fallbackPid != pid && _processesByPid.TryGetValue(_fallbackPid, out ProcessResult fallback))
                    {
                        _latestPid = _fallbackPid;
                        SetCurrentApplication(fallback);
                    }
                    else if (_latestPid == pid)
                    {
                        _latestPid = 0;
                        SetCurrentApplication(null, 0);
                    }
                }
            }
        }

        /// <summary>
        /// Clears all processes from the ProcessLoader's tracking.
        /// This should be called during system shutdown.
        /// </summary>
        public void ClearAllProcesses()
        {
            lock (_pidLock)
            {
                _processesByPid.Clear();
                _latestPid = 0;
                SetCurrentApplication(null, 0);
            }
        }
    }
}
