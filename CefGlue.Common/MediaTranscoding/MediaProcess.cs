#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>Runs an encoder process between two streams and always leaves it stopped.</summary>
internal static class MediaProcess
{
    private static int _active;
    internal static int ActiveCount => Volatile.Read(ref _active);

    // One owner for all child-process pipes. Never leave stdin feeding a dead
    // encoder or wait for stdout while an input fault keeps the pipe open.
    public static async Task RunAsync(ProcessStartInfo start, Stream output, CancellationToken ct,
        Func<Stream, CancellationToken, Task>? feed = null,
        Func<Stream, CancellationToken, Task<ReadOnlyMemory<byte>>>? validate = null)
    {
        ct.ThrowIfCancellationRequested();
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = feed != null;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new IOException("Cannot start media encoder.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        using var registration = lifetime.Token.Register(() => Kill(process));

        async Task FeedAsync()
        {
            if (feed == null) return;
            await using var stdin = process.StandardInput.BaseStream;
            await feed(stdin, lifetime.Token).ConfigureAwait(false);
        }

        async Task PumpAsync()
        {
            var stream = process.StandardOutput.BaseStream;
            if (validate != null)
            {
                var header = await validate(stream, lifetime.Token).ConfigureAwait(false);
                await output.WriteAsync(header, lifetime.Token).ConfigureAwait(false);
            }
            var buffer = new byte[8192];
            while (true)
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(30));
                var size = await stream.ReadAsync(buffer, lifetime.Token).ConfigureAwait(false);
                if (size == 0) break;
                // A paused player may block this write for as long as it likes.
                lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                await output.WriteAsync(buffer.AsMemory(0, size), lifetime.Token).ConfigureAwait(false);
            }
        }

        Interlocked.Increment(ref _active);
        // Drain stderr so that a full pipe cannot block the encoder.
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        var input = FeedAsync();
        var pump = PumpAsync();
        try
        {
            var first = await Task.WhenAny(input, pump).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            if (first == pump && !input.IsCompleted)
                throw new IOException("Encoder stopped before the end of the stream.");
            await Task.WhenAll(input, pump).ConfigureAwait(false);
            await process.WaitForExitAsync(lifetime.Token).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException($"Media encoder exited with code {process.ExitCode}.");
        }
        finally
        {
            try
            {
                lifetime.Cancel();
                try { await Task.WhenAll(input, pump, errors).ConfigureAwait(false); }
                catch { /* The original error is propagated above. */ }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    public static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { /* The process exited in the meantime. */ }
    }
}
