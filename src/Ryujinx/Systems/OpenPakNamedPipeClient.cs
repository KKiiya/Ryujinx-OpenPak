using DiscordRPC.IO;
using DiscordRPC.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Systems
{
    /// <summary>
    /// Named pipe client for Discord IPC that always observes its asynchronous reads.
    /// The client shipped with DiscordRPC can leave a canceled pipe read unobserved when
    /// the connection is closed, which surfaces as an unhandled task exception on Linux.
    /// </summary>
    public sealed class OpenPakNamedPipeClient : INamedPipeClient
    {
        private readonly object _streamLock = new();
        private readonly object _frameQueueLock = new();
        private readonly Queue<PipeFrame> _frameQueue = new();
        private readonly byte[] _buffer = new byte[PipeFrame.MAX_SIZE];

        private NamedPipeClientStream _stream;
        private CancellationTokenSource _readCancellation;
        private volatile bool _isDisposed;
        private volatile bool _isClosed = true;

        public ILogger Logger { get; set; } = new NullLogger();

        public bool IsConnected
        {
            get
            {
                if (_isClosed)
                {
                    return false;
                }

                lock (_streamLock)
                {
                    return _stream is { IsConnected: true };
                }
            }
        }

        public int ConnectedPipe { get; private set; }

        public bool Connect(int pipe)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(OpenPakNamedPipeClient));
            }

            if (pipe > 9)
            {
                throw new ArgumentOutOfRangeException(nameof(pipe), "Argument cannot be greater than 9");
            }

            int startPipe = pipe >= 0 ? pipe : 0;

            foreach (string pipeName in PipeLocation.GetPipes(startPipe))
            {
                if (AttemptConnection(pipeName))
                {
                    StartReadLoop();
                    return true;
                }
            }

            return false;
        }

        private bool AttemptConnection(string pipeName)
        {
            NamedPipeClientStream stream = null;

            try
            {
                Logger.Trace("Attempting to connect to '{0}'", pipeName);
                stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                stream.Connect(0);

                while (!stream.IsConnected)
                {
                    Thread.Sleep(10);
                }

                lock (_streamLock)
                {
                    if (_isDisposed)
                    {
                        stream.Dispose();
                        return false;
                    }

                    _stream = stream;
                    _isClosed = false;

                    int separator = pipeName.LastIndexOf('-');
                    if (separator >= 0 && int.TryParse(pipeName[(separator + 1)..], out int pipeNumber))
                    {
                        ConnectedPipe = pipeNumber;
                    }
                }

                Logger.Info("Connected to '{0}'", pipeName);
                return true;
            }
            catch (Exception e)
            {
                Logger.Error("Failed connection to {0}. {1}", pipeName, e.Message);
                stream?.Dispose();
                return false;
            }
        }

        private void StartReadLoop()
        {
            NamedPipeClientStream stream;
            CancellationToken token;

            lock (_streamLock)
            {
                if (_isClosed || _stream is null || !_stream.IsConnected)
                {
                    return;
                }

                _readCancellation?.Cancel();
                _readCancellation = new CancellationTokenSource();
                token = _readCancellation.Token;
                stream = _stream;
            }

            _ = Task.Run(() => ReadLoopAsync(stream, token));
        }

        private async Task ReadLoopAsync(NamedPipeClientStream stream, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int bytesRead = await stream.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);

                    if (bytesRead <= 0)
                    {
                        Logger.Error("Empty frame was read on {0}, aborting.", Environment.OSVersion);
                        break;
                    }

                    using MemoryStream memory = new(_buffer, 0, bytesRead);
                    PipeFrame frame = new();

                    if (!frame.ReadStream(memory))
                    {
                        Logger.Error("Pipe failed to read from the data received by the stream.");
                        break;
                    }

                    Logger.Trace("Read a frame: {0}", frame.Opcode);

                    lock (_frameQueueLock)
                    {
                        _frameQueue.Enqueue(frame);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown of a pending pipe read.
            }
            catch (IOException)
            {
                // The Discord client closed the pipe.
            }
            catch (ObjectDisposedException)
            {
                // The stream was disposed while a read was pending.
            }
            catch (Exception e)
            {
                Logger.Error("An exception occured while reading a stream: {0}", e.Message);
            }
            finally
            {
                if (!_isClosed)
                {
                    Close();
                }
            }
        }

        public bool ReadFrame(out PipeFrame frame)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(OpenPakNamedPipeClient));
            }

            lock (_frameQueueLock)
            {
                if (_frameQueue.Count == 0)
                {
                    frame = default;
                    return false;
                }

                frame = _frameQueue.Dequeue();
                return true;
            }
        }

        public bool WriteFrame(PipeFrame frame)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(OpenPakNamedPipeClient));
            }

            if (_isClosed || !IsConnected)
            {
                Logger.Error("Failed to write frame because the stream is closed");
                return false;
            }

            try
            {
                lock (_streamLock)
                {
                    if (_stream is null)
                    {
                        return false;
                    }

                    frame.WriteStream(_stream);
                }

                return true;
            }
            catch (IOException e)
            {
                Logger.Error("Failed to write frame because of a IO Exception: {0}", e.Message);
            }
            catch (ObjectDisposedException)
            {
                Logger.Warning("Failed to write frame as the stream was already disposed");
            }
            catch (InvalidOperationException)
            {
                Logger.Warning("Failed to write frame because of a invalid operation");
            }

            return false;
        }

        public void Close()
        {
            NamedPipeClientStream stream;
            CancellationTokenSource cancellation;

            lock (_streamLock)
            {
                if (_isClosed && _stream is null)
                {
                    return;
                }

                _isClosed = true;
                stream = _stream;
                _stream = null;
                cancellation = _readCancellation;
                _readCancellation = null;
            }

            try
            {
                cancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                stream?.Dispose();
            }
            catch (Exception)
            {
            }

            cancellation?.Dispose();
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            Close();
            _isDisposed = true;
        }
    }
}
