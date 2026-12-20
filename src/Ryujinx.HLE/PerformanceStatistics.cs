using Ryujinx.Common;
using Ryujinx.Common.Diagnostics;
using Ryujinx.Common.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Timers;

namespace Ryujinx.HLE
{
    public class PerformanceStatistics
    {
        private readonly Switch _device;

        private const int FrameTypeGame = 0;
        private const int PercentTypeFifo = 0;

        private readonly double[] _frameRate;
        private readonly double[] _accumulatedFrameTime;
        private readonly double[] _previousFrameTime;

        private readonly double[] _averagePercent;
        private readonly double[] _accumulatedActiveTime;
        private readonly double[] _percentLastEndTime;
        private readonly double[] _percentStartTime;

        private readonly long[] _framesRendered;
        private readonly double[] _percentTime;

        private readonly Lock[] _frameLock = [new()];
        private readonly Lock[] _percentLock = [new()];

        private readonly double _ticksToSeconds;

        private readonly System.Timers.Timer _resetTimer;

        private const int ReportIntervalTicks = 4;

        private int _reportTicks;
        private long _reportFrames;
        private double _reportSeconds;
        private double _reportMinFrameRate = double.MaxValue;
        private int _reportGc0;
        private int _reportGc1;
        private int _reportGc2;
        private TimeSpan _reportGcPause;
        private TimeSpan _reportCpuTime;
        private double _reportWallStart;

        public PerformanceStatistics(Switch device)
        {
            _device = device;

            _frameRate = new double[1];
            _accumulatedFrameTime = new double[1];
            _previousFrameTime = new double[1];

            _averagePercent = new double[1];
            _accumulatedActiveTime = new double[1];
            _percentLastEndTime = new double[1];
            _percentStartTime = new double[1];

            _framesRendered = new long[1];
            _percentTime = new double[1];

            _resetTimer = new(750);

            _resetTimer.Elapsed += ResetTimerElapsed;
            _resetTimer.AutoReset = true;

            _resetTimer.Start();

            _ticksToSeconds = 1.0 / PerformanceCounter.TicksPerSecond;
            _reportCpuTime = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
            _reportWallStart = PerformanceCounter.ElapsedTicks * _ticksToSeconds;
        }

        private void ResetTimerElapsed(object sender, ElapsedEventArgs e)
        {
            long windowFrames;
            double windowSeconds;
            double windowRate;

            lock (_frameLock[FrameTypeGame])
            {
                windowFrames = _framesRendered[FrameTypeGame];
                windowSeconds = _accumulatedFrameTime[FrameTypeGame];
            }

            CalculateFrameRate(FrameTypeGame);
            CalculateAveragePercent(PercentTypeFifo);

            windowRate = windowSeconds > 0 ? windowFrames / windowSeconds : 0;

            if (windowFrames > 0)
            {
                _reportFrames += windowFrames;
                _reportSeconds += windowSeconds;

                if (windowRate > 0 && windowRate < _reportMinFrameRate)
                {
                    _reportMinFrameRate = windowRate;
                }
            }

            if (++_reportTicks < ReportIntervalTicks)
            {
                return;
            }

            RuntimeDiagnostics.Snapshot snapshot = RuntimeDiagnostics.TakeSnapshot();

            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            TimeSpan gcPause = GC.GetTotalPauseDuration();
            TimeSpan cpuTime = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
            double wallNow = PerformanceCounter.ElapsedTicks * _ticksToSeconds;
            double wallSeconds = Math.Max(0.001, wallNow - _reportWallStart);
            double cpuCores = (cpuTime - _reportCpuTime).TotalSeconds / wallSeconds;

            bool hasActivity =
                _reportFrames > 0 ||
                snapshot.GraphicsPipelines > 0 ||
                snapshot.ComputePipelines > 0 ||
                snapshot.ShaderPrograms > 0 ||
                snapshot.JitForeground > 0 ||
                snapshot.JitRejit > 0;

            if (hasActivity)
            {
                double averageRate = _reportSeconds > 0 ? _reportFrames / _reportSeconds : 0;
                double frameTimeMs = averageRate > 0 ? 1000 / averageRate : 0;
                double minRate = _reportMinFrameRate == double.MaxValue ? averageRate : _reportMinFrameRate;
                double heapMb = GC.GetTotalMemory(false) / 1048576.0;
                double gcPauseMs = (gcPause - _reportGcPause).TotalMilliseconds;

                /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                Logger.Info?.Print(LogClass.Emulation,
                    $"[OpenPak][perf] fps={averageRate:0.0} min={minRate:0.0} frame={frameTimeMs:0.0}ms fifo={GetFifoPercent():0.0}% cpuCores={cpuCores:0.00} " +
                    $"gc={gc0 - _reportGc0}/{gc1 - _reportGc1}/{gc2 - _reportGc2} gcPause={gcPauseMs:0.0}ms heap={heapMb:0}MiB " +
                    $"pipes={snapshot.GraphicsPipelines}/{snapshot.GraphicsPipelineMs:0.0}ms(max {snapshot.GraphicsPipelineMaxMs:0.0}) " +
                    $"compute={snapshot.ComputePipelines}/{snapshot.ComputePipelineMs:0.0}ms " +
                    $"shaderProg={snapshot.ShaderPrograms}/{snapshot.ShaderProgramMs:0.0}ms(max {snapshot.ShaderProgramMaxMs:0.0}) " +
                    $"jit={snapshot.JitForeground}/{snapshot.JitForegroundMs:0.0}ms(max {snapshot.JitForegroundMaxMs:0.0}) " +
                    $"rejit={snapshot.JitRejit}/{snapshot.JitRejitMs:0.0}ms(max {snapshot.JitRejitMaxMs:0.0}) " +
                    $"galQueueWait={snapshot.GalQueueWaits}/{snapshot.GalQueueWaitMs:0.0}ms " +
                    $"galCmd={snapshot.GalCommands}/{snapshot.GalCommandMs:0.0}ms " +
                    $"galPresent={snapshot.GalPresents}/{snapshot.GalPresentMs:0.0}ms");
                */

                RuntimeDiagnostics.GalCommandTypeStat[] commandStats = RuntimeDiagnostics.TakeGalCommandTypeSnapshot();

                if (commandStats.Length > 0)
                {
                    string details = string.Join(", ", Array.ConvertAll(commandStats, stat => $"{stat.Type}:{stat.Count}:{stat.Ms:0.0}ms"));

                    // [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    // Logger.Info?.Print(LogClass.Emulation, $"[OpenPak][perf] galTop=[{details}]");
                }

                long[] bufferSetPaths = RuntimeDiagnostics.TakeBufferSetPathSnapshot();
                long bufferSetTotal = 0;

                for (int index = 0; index < bufferSetPaths.Length; index++)
                {
                    bufferSetTotal += bufferSetPaths[index];
                }

                if (bufferSetTotal > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] bufSet=[direct:{bufferSetPaths[0]},signaled:{bufferSetPaths[1]},mirror:{bufferSetPaths[2]},push:{bufferSetPaths[3]},staging:{bufferSetPaths[4]},unmapped:{bufferSetPaths[5]}]");
                    */
                }

                long[] drawPath = RuntimeDiagnostics.TakeDrawPathSnapshot();

                if (drawPath[0] + drawPath[1] + drawPath[2] + drawPath[3] > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] drawPath=[flush:{drawPath[0]},pipeLookup:{drawPath[1]},descBind:{drawPath[2]},vbBind:{drawPath[3]}]");
                    */
                }

                double[] drawTime = RuntimeDiagnostics.TakeDrawTimingSnapshot();
                double drawTimeTotal = 0;

                for (int index = 0; index < drawTime.Length; index++)
                {
                    drawTimeTotal += drawTime[index];
                }

                if (drawTimeTotal > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] drawTime=[recreate:{drawTime[0]:0.0}ms,pipe:{drawTime[1]:0.0}ms,desc:{drawTime[2]:0.0}ms,bar:{drawTime[3]:0.0}ms,bind:{drawTime[4]:0.0}ms,begin:{drawTime[5]:0.0}ms,cmd:{drawTime[6]:0.0}ms]");
                    */
                }

                double[] presentTime = RuntimeDiagnostics.TakePresentTimingSnapshot();
                double presentTotal = 0;

                for (int index = 0; index < presentTime.Length; index++)
                {
                    presentTotal += presentTime[index];
                }

                if (presentTotal > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] presentTime=[acquire:{presentTime[0]:0.0}ms,flush:{presentTime[1]:0.0}ms,record:{presentTime[2]:0.0}ms,submit:{presentTime[3]:0.0}ms,queue:{presentTime[4]:0.0}ms]");
                    */
                }

                double[] waitTime = RuntimeDiagnostics.TakeWaitTimingSnapshot();
                double waitTotal = 0;

                for (int index = 0; index < waitTime.Length; index++)
                {
                    waitTotal += waitTime[index];
                }

                if (waitTotal > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] waitTime=[pool:{waitTime[0]:0.0}ms,sync:{waitTime[1]:0.0}ms,fifo:{waitTime[2]:0.0}ms,frame:{waitTime[3]:0.0}ms,maps:{waitTime[4]:0.0}ms,interrupt:{waitTime[5]:0.0}ms,fence:{waitTime[6]:0.0}ms,bufSync:{waitTime[7]:0.0}ms,texSync:{waitTime[8]:0.0}ms]");
                    */
                }

                RuntimeDiagnostics.TakeGpuTimingSnapshot(out double[] gpuMs, out long[] gpuCounts);
                string[] gpuLabels =
                [
                    "process",
                    "fastI2m",
                    "fastUbo",
                    "write",
                    "dma",
                    "draw",
                    "updateState",
                    "stateUpdate",
                    "specMatch",
                    "shaderUpdate",
                    "shaderGet",
                    "shaderHit",
                    "shaderFind",
                    "bindings",
                    "texCommit",
                    "texBind",
                    "texSync",
                    "bufCommit",
                    "support",
                    "syncCreate",
                    "flushUbo",
                    "clear",
                    "mme",
                    "texCopy",
                    "slot24",
                    "fifoWrite",
                    "computeWrite",
                    "i2mWrite",
                    "twodWrite",
                    "dmaWrite",
                    "mmeArg",
                    "slot31",
                    "computeGet",
                    "computeTex",
                    "computeBuf",
                    "computeHit",
                ];
                string[] gpuParts = new string[gpuLabels.Length];
                int gpuPartCount = 0;

                for (int index = 0; index < gpuLabels.Length && index < gpuCounts.Length; index++)
                {
                    if (gpuCounts[index] > 0)
                    {
                        gpuParts[gpuPartCount++] = $"{gpuLabels[index]}:{gpuCounts[index]}:{gpuMs[index]:0.0}ms";
                    }
                }

                if (gpuPartCount > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] gpuTime=[{string.Join(", ", gpuParts, 0, gpuPartCount)}]");
                    */
                }

                RuntimeDiagnostics.TakeFifoCountsSnapshot(out long fifoWords, out long fifoSends);

                if (fifoWords > 0 || fifoSends > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] fifoOps=[words:{fifoWords},sends:{fifoSends}]");
                    */
                }

                long[] copyStats = RuntimeDiagnostics.TakeTextureCopySnapshot();

                if (copyStats[0] > 0)
                {
                    /* [OpenPak] Temporary performance logging, disabled to keep logs quiet.
                    Logger.Info?.Print(LogClass.Emulation,
                        $"[OpenPak][perf] copyStats=[batches:{copyStats[0]},slices:{copyStats[1]},bytes:{copyStats[2] / 1048576.0:0.0}MiB]");
                    */
                }

                RuntimeDiagnostics.TakeCopyProfileSnapshot();
            }

            _reportTicks = 0;
            _reportFrames = 0;
            _reportSeconds = 0;
            _reportMinFrameRate = double.MaxValue;
            _reportGc0 = gc0;
            _reportGc1 = gc1;
            _reportGc2 = gc2;
            _reportGcPause = gcPause;
            _reportCpuTime = cpuTime;
            _reportWallStart = wallNow;
        }

        private void CalculateFrameRate(int frameType)
        {
            double frameRate = 0;

            lock (_frameLock[frameType])
            {
                if (_accumulatedFrameTime[frameType] > 0)
                {
                    frameRate = _framesRendered[frameType] / _accumulatedFrameTime[frameType];
                }

                _frameRate[frameType] = frameRate;
                _framesRendered[frameType] = 0;
                _accumulatedFrameTime[frameType] = 0;
            }
        }

        private void CalculateAveragePercent(int percentType)
        {
            // If start time is non-zero, a percent reading is still being measured.
            // If there aren't any readings, the default should be 100% if still being measured, or 0% if not.
            double percent = (_percentStartTime[percentType] == 0) ? 0 : 100;

            lock (_percentLock[percentType])
            {
                if (_percentTime[percentType] > 0)
                {
                    percent = (_accumulatedActiveTime[percentType] / _percentTime[percentType]) * 100;
                }

                _averagePercent[percentType] = percent;
                _percentTime[percentType] = 0;
                _accumulatedActiveTime[percentType] = 0;
            }
        }

        public void RecordGameFrameTime()
        {
            RecordFrameTime(FrameTypeGame);
        }

        public void RecordFifoStart()
        {
            StartPercentTime(PercentTypeFifo);
        }

        public void RecordFifoEnd()
        {
            EndPercentTime(PercentTypeFifo);
        }

        private void StartPercentTime(int percentType)
        {
            double currentTime = PerformanceCounter.ElapsedTicks * _ticksToSeconds;

            _percentStartTime[percentType] = currentTime;
        }

        private void EndPercentTime(int percentType)
        {
            double currentTime = PerformanceCounter.ElapsedTicks * _ticksToSeconds;
            double elapsedTime = currentTime - _percentLastEndTime[percentType];
            double elapsedActiveTime = currentTime - _percentStartTime[percentType];

            lock (_percentLock[percentType])
            {
                _accumulatedActiveTime[percentType] += elapsedActiveTime;
                _percentTime[percentType] += elapsedTime;
            }

            _percentLastEndTime[percentType] = currentTime;
            _percentStartTime[percentType] = 0;
        }

        private void RecordFrameTime(int frameType)
        {
            double currentFrameTime = PerformanceCounter.ElapsedTicks * _ticksToSeconds;
            double elapsedFrameTime = currentFrameTime - _previousFrameTime[frameType];

            _previousFrameTime[frameType] = currentFrameTime;

            lock (_frameLock[frameType])
            {
                _accumulatedFrameTime[frameType] += elapsedFrameTime;

                _framesRendered[frameType]++;
            }
        }

        public double GetGameFrameRate()
        {
            return _frameRate[FrameTypeGame];
        }

        public double GetFifoPercent()
        {
            return _averagePercent[PercentTypeFifo];
        }

        public double GetGameFrameTime()
        {
            return 1000 / _frameRate[FrameTypeGame];
        }

        public string FormatFifoPercent()
        {
            double fifoPercent = GetFifoPercent();

            return $"FIFO: {fifoPercent:00.00}%";
        }
    }
}
