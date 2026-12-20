using System;
using System.Collections.Generic;
using System.Threading;

namespace Ryujinx.Common.Diagnostics
{
    /// <summary>
    /// Lightweight counters for runtime performance diagnostics.
    /// </summary>
    public static class RuntimeDiagnostics
    {
        private const int MaxGalCommandTypes = 128;
        private const int MaxGpuTimingSlots = 40;
        private const int CopyProfileSlots = 64;
        private const int CopyProfileTopCount = 8;

        public const int GpuSlotProcess = 0;
        public const int GpuSlotFastI2m = 1;
        public const int GpuSlotFastUbo = 2;
        public const int GpuSlotThreedWrite = 3;
        public const int GpuSlotDma = 4;
        public const int GpuSlotDraw = 5;
        public const int GpuSlotUpdateState = 6;
        public const int GpuSlotStateUpdate = 7;
        public const int GpuSlotSpecMatch = 8;
        public const int GpuSlotShaderUpdate = 9;
        public const int GpuSlotShaderGet = 10;
        public const int GpuSlotShaderHitCheck = 11;
        public const int GpuSlotShaderTryFind = 12;
        public const int GpuSlotCommitBindings = 13;
        public const int GpuSlotTexCommit = 14;
        public const int GpuSlotTexBindings = 15;
        public const int GpuSlotTexSync = 16;
        public const int GpuSlotBufCommit = 17;
        public const int GpuSlotSupportCommit = 18;
        public const int GpuSlotSyncCreate = 19;
        public const int GpuSlotFlushUbo = 20;
        public const int GpuSlotClear = 21;
        public const int GpuSlotMme = 22;
        public const int GpuSlotTexCopy = 23;
        public const int GpuSlotFifoWrite = 25;
        public const int GpuSlotComputeWrite = 26;
        public const int GpuSlotI2mWrite = 27;
        public const int GpuSlotTwodWrite = 28;
        public const int GpuSlotDmaWrite = 29;
        public const int GpuSlotMmeArg = 30;
        public const int GpuSlotComputeGet = 32;
        public const int GpuSlotComputeTex = 33;
        public const int GpuSlotComputeBuf = 34;
        public const int GpuSlotComputeHit = 35;

        private static readonly long[] _galCommandTypeCounts = new long[MaxGalCommandTypes];
        private static readonly long[] _galCommandTypeTicks = new long[MaxGalCommandTypes];
        private static readonly long[] _bufferSetPathCounts = new long[6];
        private static readonly long[] _drawPathCounts = new long[4];
        private static readonly long[] _drawTimingTicks = new long[8];
        private static readonly long[] _presentTimingTicks = new long[6];
        private static readonly long[] _waitTimingTicks = new long[9];
        private static readonly long[] _gpuTimingCounts = new long[MaxGpuTimingSlots];
        private static readonly long[] _gpuTimingTicks = new long[MaxGpuTimingSlots];
        private static readonly long[] _copyStats = new long[4];
        private static readonly Lock _copyProfileLock = new();
        private static readonly int[] _copyProfileWidths = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileHeights = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileLayers = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileLevels = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileBpps = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileDstWidths = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileDstHeights = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileDstLayers = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileDstLevels = new int[CopyProfileSlots];
        private static readonly int[] _copyProfileDstBpps = new int[CopyProfileSlots];
        private static readonly ulong[] _copyProfileFromAddresses = new ulong[CopyProfileSlots];
        private static readonly ulong[] _copyProfileToAddresses = new ulong[CopyProfileSlots];
        private static readonly int[] _copyProfileFlags = new int[CopyProfileSlots];
        private static readonly long[] _copyProfileSlices = new long[CopyProfileSlots];
        private static readonly long[] _copyProfileBytes = new long[CopyProfileSlots];
        private static long _graphicsPipelines;
        private static long _graphicsPipelineTicks;
        private static long _graphicsPipelineMaxTicks;

        private static long _computePipelines;
        private static long _computePipelineTicks;
        private static long _computePipelineMaxTicks;

        private static long _shaderPrograms;
        private static long _shaderProgramTicks;
        private static long _shaderProgramMaxTicks;

        private static long _jitForeground;
        private static long _jitForegroundTicks;
        private static long _jitForegroundMaxTicks;

        private static long _jitRejit;
        private static long _jitRejitTicks;
        private static long _jitRejitMaxTicks;

        private static long _galQueueWaits;
        private static long _galQueueWaitTicks;

        private static long _galCommands;
        private static long _galCommandTicks;

        private static long _galPresents;
        private static long _galPresentTicks;

        private static long _fifoWords;
        private static long _fifoSends;

        public readonly record struct Snapshot(
            long GraphicsPipelines,
            double GraphicsPipelineMs,
            double GraphicsPipelineMaxMs,
            long ComputePipelines,
            double ComputePipelineMs,
            double ComputePipelineMaxMs,
            long ShaderPrograms,
            double ShaderProgramMs,
            double ShaderProgramMaxMs,
            long JitForeground,
            double JitForegroundMs,
            double JitForegroundMaxMs,
            long JitRejit,
            double JitRejitMs,
            double JitRejitMaxMs,
            long GalQueueWaits,
            double GalQueueWaitMs,
            long GalCommands,
            double GalCommandMs,
            long GalPresents,
            double GalPresentMs);

        public static void RecordGraphicsPipeline(long elapsedTicks)
        {
            Record(elapsedTicks, ref _graphicsPipelines, ref _graphicsPipelineTicks, ref _graphicsPipelineMaxTicks);
        }

        public static void RecordComputePipeline(long elapsedTicks)
        {
            Record(elapsedTicks, ref _computePipelines, ref _computePipelineTicks, ref _computePipelineMaxTicks);
        }

        public static void RecordShaderProgram(long elapsedTicks)
        {
            Record(elapsedTicks, ref _shaderPrograms, ref _shaderProgramTicks, ref _shaderProgramMaxTicks);
        }

        public static void RecordJitForeground(long elapsedTicks)
        {
            Record(elapsedTicks, ref _jitForeground, ref _jitForegroundTicks, ref _jitForegroundMaxTicks);
        }

        public static void RecordJitRejit(long elapsedTicks)
        {
            Record(elapsedTicks, ref _jitRejit, ref _jitRejitTicks, ref _jitRejitMaxTicks);
        }

        public static void RecordGalQueueWait(long elapsedTicks)
        {
            Interlocked.Increment(ref _galQueueWaits);
            Interlocked.Add(ref _galQueueWaitTicks, elapsedTicks);
        }

        public static void RecordGalCommandBatch(long elapsedTicks, int commands)
        {
            Interlocked.Add(ref _galCommands, commands);
            Interlocked.Add(ref _galCommandTicks, elapsedTicks);
        }

        public static void RecordGalPresent(long elapsedTicks)
        {
            Interlocked.Increment(ref _galPresents);
            Interlocked.Add(ref _galPresentTicks, elapsedTicks);
        }

        public static void RecordBufferSetPath(int path)
        {
            if ((uint)path < (uint)_bufferSetPathCounts.Length)
            {
                Interlocked.Increment(ref _bufferSetPathCounts[path]);
            }
        }

        public static long[] TakeBufferSetPathSnapshot()
        {
            long[] result = new long[_bufferSetPathCounts.Length];

            for (int index = 0; index < result.Length; index++)
            {
                result[index] = Interlocked.Exchange(ref _bufferSetPathCounts[index], 0);
            }

            return result;
        }

        public static void RecordDrawPath(int path, long count = 1)
        {
            if ((uint)path < (uint)_drawPathCounts.Length)
            {
                Interlocked.Add(ref _drawPathCounts[path], count);
            }
        }

        public static long[] TakeDrawPathSnapshot()
        {
            long[] result = new long[_drawPathCounts.Length];

            for (int index = 0; index < result.Length; index++)
            {
                result[index] = Interlocked.Exchange(ref _drawPathCounts[index], 0);
            }

            return result;
        }

        public static void RecordDrawTiming(int slot, long elapsedTicks)
        {
            if ((uint)slot < (uint)_drawTimingTicks.Length && elapsedTicks > 0)
            {
                Interlocked.Add(ref _drawTimingTicks[slot], elapsedTicks);
            }
        }

        public static double[] TakeDrawTimingSnapshot()
        {
            double tickToMs = 1000.0 / PerformanceCounter.TicksPerSecond;
            double[] result = new double[_drawTimingTicks.Length];

            for (int index = 0; index < result.Length; index++)
            {
                result[index] = TicksToMs(Interlocked.Exchange(ref _drawTimingTicks[index], 0), tickToMs);
            }

            return result;
        }

        public static void RecordPresentTiming(int slot, long elapsedTicks)
        {
            if ((uint)slot < (uint)_presentTimingTicks.Length && elapsedTicks > 0)
            {
                Interlocked.Add(ref _presentTimingTicks[slot], elapsedTicks);
            }
        }

        public static double[] TakePresentTimingSnapshot()
        {
            double tickToMs = 1000.0 / PerformanceCounter.TicksPerSecond;
            double[] result = new double[_presentTimingTicks.Length];

            for (int index = 0; index < result.Length; index++)
            {
                result[index] = TicksToMs(Interlocked.Exchange(ref _presentTimingTicks[index], 0), tickToMs);
            }

            return result;
        }

        public static void RecordWaitTiming(int slot, long elapsedTicks)
        {
            if ((uint)slot < (uint)_waitTimingTicks.Length && elapsedTicks > 0)
            {
                Interlocked.Add(ref _waitTimingTicks[slot], elapsedTicks);
            }
        }

        public static double[] TakeWaitTimingSnapshot()
        {
            double tickToMs = 1000.0 / PerformanceCounter.TicksPerSecond;
            double[] result = new double[_waitTimingTicks.Length];

            for (int index = 0; index < result.Length; index++)
            {
                result[index] = TicksToMs(Interlocked.Exchange(ref _waitTimingTicks[index], 0), tickToMs);
            }

            return result;
        }

        public static void RecordFifoCounts(int words, int sends)
        {
            Interlocked.Add(ref _fifoWords, words);
            Interlocked.Add(ref _fifoSends, sends);
        }

        public static void TakeFifoCountsSnapshot(out long words, out long sends)
        {
            words = Interlocked.Exchange(ref _fifoWords, 0);
            sends = Interlocked.Exchange(ref _fifoSends, 0);
        }

        public static void RecordGpuTiming(int slot, long elapsedTicks)
        {
            if ((uint)slot < (uint)_gpuTimingCounts.Length && elapsedTicks > 0)
            {
                Interlocked.Increment(ref _gpuTimingCounts[slot]);
                Interlocked.Add(ref _gpuTimingTicks[slot], elapsedTicks);
            }
        }

        public static void TakeGpuTimingSnapshot(out double[] ms, out long[] counts)
        {
            double tickToMs = 1000.0 / PerformanceCounter.TicksPerSecond;
            ms = new double[_gpuTimingTicks.Length];
            counts = new long[_gpuTimingCounts.Length];

            for (int index = 0; index < ms.Length; index++)
            {
                counts[index] = Interlocked.Exchange(ref _gpuTimingCounts[index], 0);
                ms[index] = TicksToMs(Interlocked.Exchange(ref _gpuTimingTicks[index], 0), tickToMs);
            }
        }

        public static void RecordTextureCopyBatch(int slices)
        {
            Interlocked.Increment(ref _copyStats[0]);
            Interlocked.Add(ref _copyStats[1], slices);
        }

        public static void RecordTextureCopyBytes(long bytes)
        {
            Interlocked.Add(ref _copyStats[2], bytes);
        }

        public static void RecordTextureCopyProfile(
            int width,
            int height,
            int layers,
            int levels,
            int bpp,
            int sliceLevel,
            int dstWidth,
            int dstHeight,
            int dstLayers,
            int dstLevels,
            int dstBpp,
            ulong fromAddress,
            ulong toAddress,
            bool sourceBound,
            long bytes)
        {
            int flags = (sliceLevel > 0 ? 1 : 0) | (sourceBound ? 2 : 0);

            lock (_copyProfileLock)
            {
                int start = (int)((fromAddress ^ (toAddress * 0x9E3779B97F4A7C15UL) ^ ((ulong)dstLayers << 40) ^ ((ulong)dstLevels << 52)) & (CopyProfileSlots - 1));
                int slot = -1;

                for (int probe = 0; probe < CopyProfileSlots; probe++)
                {
                    int index = (start + probe) & (CopyProfileSlots - 1);

                    if (_copyProfileWidths[index] == width &&
                        _copyProfileHeights[index] == height &&
                        _copyProfileLayers[index] == layers &&
                        _copyProfileLevels[index] == levels &&
                        _copyProfileBpps[index] == bpp &&
                        _copyProfileDstWidths[index] == dstWidth &&
                        _copyProfileDstHeights[index] == dstHeight &&
                        _copyProfileDstLayers[index] == dstLayers &&
                        _copyProfileDstLevels[index] == dstLevels &&
                        _copyProfileDstBpps[index] == dstBpp &&
                        _copyProfileFromAddresses[index] == fromAddress &&
                        _copyProfileToAddresses[index] == toAddress &&
                        _copyProfileFlags[index] == flags)
                    {
                        slot = index;
                        break;
                    }

                    if (_copyProfileWidths[index] == 0)
                    {
                        _copyProfileWidths[index] = width;
                        _copyProfileHeights[index] = height;
                        _copyProfileLayers[index] = layers;
                        _copyProfileLevels[index] = levels;
                        _copyProfileBpps[index] = bpp;
                        _copyProfileDstWidths[index] = dstWidth;
                        _copyProfileDstHeights[index] = dstHeight;
                        _copyProfileDstLayers[index] = dstLayers;
                        _copyProfileDstLevels[index] = dstLevels;
                        _copyProfileDstBpps[index] = dstBpp;
                        _copyProfileFromAddresses[index] = fromAddress;
                        _copyProfileToAddresses[index] = toAddress;
                        _copyProfileFlags[index] = flags;
                        slot = index;
                        break;
                    }
                }

                if (slot >= 0)
                {
                    _copyProfileSlices[slot]++;
                    _copyProfileBytes[slot] += bytes;
                }
            }
        }

        public readonly record struct CopyProfileStat(
            int Width,
            int Height,
            int Layers,
            int Levels,
            int Bpp,
            int DstWidth,
            int DstHeight,
            int DstLayers,
            int DstLevels,
            int DstBpp,
            ulong FromAddress,
            ulong ToAddress,
            bool MipSlice,
            bool SourceBound,
            long Slices,
            long Bytes);

        public static CopyProfileStat[] TakeCopyProfileSnapshot()
        {
            List<CopyProfileStat> stats = [];

            lock (_copyProfileLock)
            {
                for (int index = 0; index < CopyProfileSlots; index++)
                {
                    int width = _copyProfileWidths[index];

                    if (width == 0)
                    {
                        continue;
                    }

                    int flags = _copyProfileFlags[index];

                    stats.Add(new CopyProfileStat(
                        width,
                        _copyProfileHeights[index],
                        _copyProfileLayers[index],
                        _copyProfileLevels[index],
                        _copyProfileBpps[index],
                        _copyProfileDstWidths[index],
                        _copyProfileDstHeights[index],
                        _copyProfileDstLayers[index],
                        _copyProfileDstLevels[index],
                        _copyProfileDstBpps[index],
                        _copyProfileFromAddresses[index],
                        _copyProfileToAddresses[index],
                        (flags & 1) != 0,
                        (flags & 2) != 0,
                        _copyProfileSlices[index],
                        _copyProfileBytes[index]));

                    _copyProfileWidths[index] = 0;
                    _copyProfileFlags[index] = 0;
                    _copyProfileSlices[index] = 0;
                    _copyProfileBytes[index] = 0;
                }
            }

            stats.Sort(static (left, right) => right.Bytes.CompareTo(left.Bytes));

            if (stats.Count > CopyProfileTopCount)
            {
                stats.RemoveRange(CopyProfileTopCount, stats.Count - CopyProfileTopCount);
            }

            return stats.ToArray();
        }

        public static long[] TakeTextureCopySnapshot()
        {
            long[] result = new long[_copyStats.Length];

            for (int index = 0; index < result.Length; index++)
            {
                result[index] = Interlocked.Exchange(ref _copyStats[index], 0);
            }

            return result;
        }

        public static void RecordGalCommandType(int commandType, long elapsedTicks)
        {
            if ((uint)commandType < MaxGalCommandTypes)
            {
                Interlocked.Add(ref _galCommandTypeCounts[commandType], 1);
                Interlocked.Add(ref _galCommandTypeTicks[commandType], elapsedTicks);
            }
        }

        public readonly record struct GalCommandTypeStat(int Type, long Count, double Ms);

        public static GalCommandTypeStat[] TakeGalCommandTypeSnapshot()
        {
            double tickToMs = 1000.0 / PerformanceCounter.TicksPerSecond;
            List<GalCommandTypeStat> stats = [];

            for (int index = 0; index < MaxGalCommandTypes; index++)
            {
                long count = Interlocked.Exchange(ref _galCommandTypeCounts[index], 0);

                if (count == 0)
                {
                    Interlocked.Exchange(ref _galCommandTypeTicks[index], 0);
                    continue;
                }

                long ticks = Interlocked.Exchange(ref _galCommandTypeTicks[index], 0);
                stats.Add(new GalCommandTypeStat(index, count, TicksToMs(ticks, tickToMs)));
            }

            stats.Sort(static (left, right) => right.Ms.CompareTo(left.Ms));

            if (stats.Count > 20)
            {
                stats.RemoveRange(20, stats.Count - 20);
            }

            return stats.ToArray();
        }

        public static Snapshot TakeSnapshot()
        {
            double tickToMs = 1000.0 / PerformanceCounter.TicksPerSecond;

            return new Snapshot(
                Interlocked.Exchange(ref _graphicsPipelines, 0),
                TicksToMs(Interlocked.Exchange(ref _graphicsPipelineTicks, 0), tickToMs),
                TicksToMs(Interlocked.Exchange(ref _graphicsPipelineMaxTicks, 0), tickToMs),
                Interlocked.Exchange(ref _computePipelines, 0),
                TicksToMs(Interlocked.Exchange(ref _computePipelineTicks, 0), tickToMs),
                TicksToMs(Interlocked.Exchange(ref _computePipelineMaxTicks, 0), tickToMs),
                Interlocked.Exchange(ref _shaderPrograms, 0),
                TicksToMs(Interlocked.Exchange(ref _shaderProgramTicks, 0), tickToMs),
                TicksToMs(Interlocked.Exchange(ref _shaderProgramMaxTicks, 0), tickToMs),
                Interlocked.Exchange(ref _jitForeground, 0),
                TicksToMs(Interlocked.Exchange(ref _jitForegroundTicks, 0), tickToMs),
                TicksToMs(Interlocked.Exchange(ref _jitForegroundMaxTicks, 0), tickToMs),
                Interlocked.Exchange(ref _jitRejit, 0),
                TicksToMs(Interlocked.Exchange(ref _jitRejitTicks, 0), tickToMs),
                TicksToMs(Interlocked.Exchange(ref _jitRejitMaxTicks, 0), tickToMs),
                Interlocked.Exchange(ref _galQueueWaits, 0),
                TicksToMs(Interlocked.Exchange(ref _galQueueWaitTicks, 0), tickToMs),
                Interlocked.Exchange(ref _galCommands, 0),
                TicksToMs(Interlocked.Exchange(ref _galCommandTicks, 0), tickToMs),
                Interlocked.Exchange(ref _galPresents, 0),
                TicksToMs(Interlocked.Exchange(ref _galPresentTicks, 0), tickToMs));
        }

        private static void Record(long elapsedTicks, ref long count, ref long totalTicks, ref long maxTicks)
        {
            Interlocked.Increment(ref count);
            Interlocked.Add(ref totalTicks, elapsedTicks);

            long currentMax = Interlocked.Read(ref maxTicks);

            while (elapsedTicks > currentMax)
            {
                long previousMax = Interlocked.CompareExchange(ref maxTicks, elapsedTicks, currentMax);

                if (previousMax == currentMax)
                {
                    break;
                }

                currentMax = previousMax;
            }
        }

        private static double TicksToMs(long ticks, double tickToMs)
        {
            return ticks * tickToMs;
        }
    }
}
