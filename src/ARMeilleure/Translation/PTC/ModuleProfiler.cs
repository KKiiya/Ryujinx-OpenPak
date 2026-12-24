using ARMeilleure.State;
using Ryujinx.Common.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ARMeilleure.Translation.PTC
{
    /// <summary>
    /// The translation cache only covers the program itself, not the modules it loads while it runs, as their address
    /// changes every time. This remembers which functions of a module were used, by their offset, and translates
    /// them in the background as soon as the module is loaded again.
    /// </summary>
    internal sealed class ModuleProfiler
    {
        private const uint Magic = 0x4650444D; // MDPF
        private const int MaxFunctions = 1 << 20;
        private const int SaveIntervalMs = 15000;

        private sealed class Module
        {
            public ulong Address;
            public ulong Size;
            public string Path;
            public volatile bool Removed;
            public volatile bool Changed;

            public int LastOrder;

            // By offset. The order is the one of their first use.
            public readonly ConcurrentDictionary<uint, (ExecutionMode Mode, bool HighCq, int Order)> Functions = new();
        }

        private readonly Translator _translator;
        private readonly Lock _lock = new();
        private readonly Lock _saveLock = new();
        private readonly List<Thread> _threads = [];
        private volatile Module[] _modules = [];
        private volatile bool _stopped;
        private Timer _timer;

        public ModuleProfiler(Translator translator)
        {
            _translator = translator;
        }

        public void Add(ulong address, ulong size, string directory, string name)
        {
            Module module = new()
            {
                Address = address,
                Size = size,
                Path = Path.Combine(directory, $"module-{name}.info"),
            };

            Load(module);

            // What the module needs first is ready first.
            (uint Offset, ExecutionMode Mode, bool HighCq)[] functions = module.Functions
                .OrderBy(x => x.Value.Order)
                .Select(x => (x.Key, x.Value.Mode, x.Value.HighCq))
                .ToArray();

            lock (_lock)
            {
                if (_stopped)
                {
                    return;
                }

                _modules = [.. _modules, module];
                _timer ??= new Timer(_ => Save(), null, SaveIntervalMs, SaveIntervalMs);

                if (functions.Length != 0)
                {
                    Prepare(module, functions);
                }
            }
        }

        public void Remove(ulong address, ulong size)
        {
            if (_modules.Length == 0)
            {
                return;
            }

            lock (_lock)
            {
                Module[] removed = _modules.Where(x => x.Address < address + size && address < x.Address + x.Size).ToArray();

                if (removed.Length == 0)
                {
                    return;
                }

                foreach (Module module in removed)
                {
                    module.Removed = true;
                }

                Save();
                _modules = _modules.Except(removed).ToArray();
            }
        }

        public void Record(ulong address, ExecutionMode mode, bool highCq)
        {
            foreach (Module module in _modules)
            {
                if (address - module.Address < module.Size)
                {
                    module.Functions.AddOrUpdate(
                        (uint)(address - module.Address),
                        _ => (mode, highCq, Interlocked.Increment(ref module.LastOrder)),
                        (_, known) => (mode, highCq || known.HighCq, known.Order));
                    module.Changed = true;

                    return;
                }
            }
        }

        public void Stop()
        {
            Thread[] threads;

            lock (_lock)
            {
                _stopped = true;
                threads = [.. _threads];
                _timer?.Dispose();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            Save();
        }

        private void Prepare(Module module, (uint Offset, ExecutionMode Mode, bool HighCq)[] functions)
        {
            int next = -1;
            int translated = 0;
            int threadCount = Math.Max(1, Environment.ProcessorCount * 3 / 4);
            int running = threadCount;
            long start = Stopwatch.GetTimestamp();

            void TranslateFunctions()
            {
                try
                {
                    int index;

                    while (!_stopped && !module.Removed && (index = Interlocked.Increment(ref next)) < functions.Length)
                    {
                        (uint offset, ExecutionMode mode, bool highCq) = functions[index];

                        if (_translator.TranslateAhead(module.Address + offset, mode, highCq))
                        {
                            Interlocked.Increment(ref translated);
                        }
                    }
                }
                catch (Exception e)
                {
                    // The functions left are translated when they are called, as without a profile.
                    Logger.Warning?.Print(LogClass.Ptc, $"Module functions not translated ahead: {e.Message}");
                }

                if (Interlocked.Decrement(ref running) == 0)
                {
                    Logger.Info?.Print(LogClass.Ptc, $"{translated} of {functions.Length} module functions translated ahead in {Stopwatch.GetElapsedTime(start).TotalSeconds:F1} s | Thread count: {threadCount}");
                }
            }

            for (int i = 0; i < threadCount; i++)
            {
                Thread thread = new(TranslateFunctions)
                {
                    Name = $"CPU.ModuleTranslatorThread.{i}",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal, // the program itself runs at the same time
                };

                _threads.Add(thread);
                thread.Start();
            }
        }

        private static void Load(Module module)
        {
            try
            {
                if (!File.Exists(module.Path))
                {
                    return;
                }

                using BinaryReader reader = new(File.OpenRead(module.Path));

                if (reader.ReadUInt32() != Magic || reader.ReadUInt64() != module.Size)
                {
                    return;
                }

                int count = reader.ReadInt32();

                if ((uint)count > MaxFunctions)
                {
                    return;
                }

                for (int i = 0; i < count; i++)
                {
                    uint offset = reader.ReadUInt32();
                    ExecutionMode mode = (ExecutionMode)reader.ReadByte();
                    bool highCq = reader.ReadBoolean();

                    if (offset < module.Size && Enum.IsDefined(mode))
                    {
                        module.Functions[offset] = (mode, highCq, ++module.LastOrder);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Warning?.Print(LogClass.Ptc, $"Module profile not read: {e.Message}");
            }
        }

        private void Save()
        {
            lock (_saveLock)
            {
                foreach (Module module in _modules)
                {
                    if (!module.Changed)
                    {
                        continue;
                    }

                    module.Changed = false;

                    try
                    {
                        string temporary = module.Path + ".tmp";

                        using (BinaryWriter writer = new(File.Create(temporary)))
                        {
                            KeyValuePair<uint, (ExecutionMode Mode, bool HighCq, int Order)>[] functions = module.Functions.ToArray();

                            Array.Sort(functions, (x, y) => x.Value.Order.CompareTo(y.Value.Order));

                            writer.Write(Magic);
                            writer.Write(module.Size);
                            writer.Write(functions.Length);

                            foreach ((uint offset, (ExecutionMode mode, bool highCq, _)) in functions)
                            {
                                writer.Write(offset);
                                writer.Write((byte)mode);
                                writer.Write(highCq);
                            }
                        }

                        File.Move(temporary, module.Path, true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Logger.Warning?.Print(LogClass.Ptc, $"Module profile not saved: {e.Message}");
                    }
                }
            }
        }
    }
}
