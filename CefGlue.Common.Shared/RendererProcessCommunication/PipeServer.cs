using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.Shared.RendererProcessCommunication
{
    internal sealed class PipeServer : IDisposable
    {
        private const int MaxErrorsAllowed = 5;
        private readonly CancellationTokenSource _shutdown = new();
        private int _disposed;

        public event Action<string> MessageReceived;
        internal Task Completion { get; }

        public PipeServer(string pipeName)
        {
            var token = _shutdown.Token;
            Completion = Task.Run(() => ListenAsync(pipeName, token));
        }

        private async Task ListenAsync(string pipeName, CancellationToken token)
        {
            var errorCount = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    // A renderer can disappear after sending only part of a crash report.
                    var message = await new PipeStream(pipe).ReadStringAsync(token).ConfigureAwait(false);
                    MessageReceived?.Invoke(message);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    if (++errorCount > MaxErrorsAllowed) return;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            MessageReceived = null;
            _shutdown.Cancel();
            _shutdown.Dispose();
        }
    }
}
