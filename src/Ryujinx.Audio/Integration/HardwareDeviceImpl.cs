using Ryujinx.Audio.Common;
using System;
using System.Runtime.InteropServices;

namespace Ryujinx.Audio.Integration
{
    public class HardwareDeviceImpl : IHardwareDevice
    {
        private const uint MaxQueuedAudioMilliseconds = 50;

        private readonly IHardwareDeviceSession _session;
        private readonly uint _channelCount;
        private readonly uint _sampleRate;
        private uint _currentBufferTag;
        private ulong _queuedSampleCount;

        private readonly byte[] _buffer;

        public HardwareDeviceImpl(IHardwareDeviceDriver deviceDriver, uint channelCount, uint sampleRate)
        {
            _session = deviceDriver.OpenDeviceSession(IHardwareDeviceDriver.Direction.Output, null, SampleFormat.PcmInt16, sampleRate, channelCount);
            _channelCount = channelCount;
            _sampleRate = sampleRate;
            _currentBufferTag = 0;

            _buffer = new byte[Constants.TargetSampleCount * channelCount * sizeof(ushort)];

            _session.Start();
        }

        public void AppendBuffer(ReadOnlySpan<short> data, uint channelCount)
        {
            // The renderer's clock continues running when host playback stalls. Bound the
            // backlog using backend consumption, not elapsed time, so it cannot accumulate
            // seconds of delayed audio. Dropped frames must not count as queued samples.
            ulong pendingSamples = _queuedSampleCount - _session.GetPlayedSampleCount();
            ulong maxQueuedSamples = (ulong)_sampleRate * MaxQueuedAudioMilliseconds / 1000;

            if (pendingSamples + Constants.TargetSampleCount > maxQueuedSamples)
            {
                return;
            }

            data.CopyTo(MemoryMarshal.Cast<byte, short>(new Span<byte>(_buffer)));

            _session.QueueBuffer(new AudioBuffer
            {
                DataPointer = _currentBufferTag++,
                Data = _buffer,
                DataSize = (ulong)_buffer.Length,
            });

            _currentBufferTag %= 4;
            _queuedSampleCount += Constants.TargetSampleCount;
        }

        public void SetVolume(float volume)
        {
            _session.SetVolume(volume);
        }

        public float GetVolume()
        {
            return _session.GetVolume();
        }

        public uint GetChannelCount()
        {
            return _channelCount;
        }

        public uint GetSampleRate()
        {
            return _sampleRate;
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Dispose(true);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _session.Dispose();
            }
        }
    }
}
