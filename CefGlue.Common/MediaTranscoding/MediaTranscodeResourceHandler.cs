#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.MediaTranscoding;

/// <summary>How the page will consume the response: a media URL, decoded frames, or whichever the first backend offers.</summary>
internal enum MediaTransport { Element, Negotiate, Frames }

/// <summary>
/// Streams one media request from the first backend that produces data. The next backend is tried
/// only while nothing has been sent. A slow consumer blocks the backend through the pipe.
/// </summary>
internal sealed class MediaTranscodeResourceHandler : CefResourceHandler
{
    private static readonly ConcurrentDictionary<MediaTranscodeResourceHandler, MediaTranscodeKind> Active = new();
    internal static int ActiveStreams => Active.Count;
    internal static int ActiveVideoStreams => Active.Values.Count(kind => kind == MediaTranscodeKind.Video);

    internal static void CancelActiveStreams()
    {
        foreach (var stream in Active.Keys) stream.Cancel();
    }

    private readonly IReadOnlyList<IMediaTranscodeBackend> _backends = [];
    internal MediaTranscodeRequest? Request { get; }
    private readonly MediaTransport _transport;
    private readonly CancellationToken _browserLifetime;
    private readonly CancellationTokenSource _cts = new();
    private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024,
        useSynchronizationContext: false));

    private string _statusText = "OK";
    private bool _retryFrames;
    internal int StatusCode { get; private set; } = 200;
    internal string ContentType { get; private set; } = "text/plain";

    public MediaTranscodeResourceHandler(IReadOnlyList<IMediaTranscodeBackend> backends, MediaTranscodeRequest request,
        CancellationToken browserLifetime = default, MediaTransport transport = MediaTransport.Element)
    {
        _backends = backends;
        Request = request;
        _browserLifetime = browserLifetime;
        _transport = transport;
    }

    /// <summary>Creates a fixed error response.</summary>
    public MediaTranscodeResourceHandler(int statusCode, string message)
    {
        Fail(statusCode, message);
        _pipe.Writer.Complete();
    }

    private void Fail(int statusCode, string message)
    {
        StatusCode = statusCode;
        _statusText = message;
        _pipe.Writer.Write(Encoding.UTF8.GetBytes(message));
    }

    protected override bool Open(CefRequest request, out bool handleRequest, CefCallback callback)
    {
        request?.Dispose();
        handleRequest = Request == null;
        if (handleRequest)
        {
            callback?.Dispose();
            return true;
        }

        _ = Task.Run(() => RunAsync(opened =>
        {
            if (callback == null) return;
            using (callback)
            {
                if (opened) callback.Continue();
                else callback.Cancel();
            }
        }));
        return true;
    }

    /// <summary>Runs the request. Calls <paramref name="opened"/> once, when the headers are final or the request was cancelled.</summary>
    internal async Task RunAsync(Action<bool> opened)
    {
        var kind = Request!.Kind;
        var slots = kind == MediaTranscodeKind.Video ? CefRuntimeLoader.MediaTranscode.Video.Slots : null;
        var ownsSlot = false;
        var isOpen = false;
        void Complete(bool success)
        {
            if (isOpen) return;
            isOpen = true;
            opened(success);
        }

        using var registration = _browserLifetime.Register(Cancel);
        try
        {
            // CEF can open the replacement source before cancellation of the previous
            // encoder has finished. Allow one short handoff without exceeding the cap.
            ownsSlot = slots == null || await slots.WaitAsync(TimeSpan.FromMilliseconds(1200), _cts.Token).ConfigureAwait(false);
            if (ownsSlot)
            {
                Active.TryAdd(this, kind);
                await StreamAsync(() => Complete(true)).ConfigureAwait(false);
            }
            else Fail(503, "Video stream limit reached");
        }
        catch (Exception e) when (e is not OperationCanceledException || !_cts.IsCancellationRequested)
        {
            if (!isOpen) Fail(502, $"{kind} transcoding failed");
        }
        catch { /* Cancelled. */ }
        finally
        {
            if (ownsSlot) slots?.Release();
            Active.TryRemove(this, out _);
            try { Complete(!_cts.IsCancellationRequested); }
            finally { await _pipe.Writer.CompleteAsync().ConfigureAwait(false); }
        }
    }

    private static bool IsAvailable(IMediaTranscodeBackend backend)
    {
        try { return backend.IsAvailable(); }
        catch { return false; }
    }

    private async Task StreamAsync(Action opened)
    {
        var found = false;
        var triedFrames = false;
        // Check each backend only when its turn comes. The check may extract an embedded FFmpeg.
        foreach (var backend in _backends.Where(IsAvailable))
        {
            found = true;
            _cts.Token.ThrowIfCancellationRequested();
            // fetch() can consume decoded frames. Ordinary media URLs need a container.
            // A 204 hands playback back to the element without starting the encoder twice.
            var frames = MediaFrameWriter.IsUsedBy(backend);
            if (_transport == MediaTransport.Negotiate && !frames)
            {
                _retryFrames = !triedFrames && _backends.Any(b => MediaFrameWriter.IsUsedBy(b) && IsAvailable(b));
                StatusCode = 204;
                _statusText = "No Content";
                return;
            }
            if (_transport != MediaTransport.Negotiate && frames != (_transport == MediaTransport.Frames)) continue;
            triedFrames |= frames;

            var stream = StreamAsync(backend);
            if (await HasDataAsync(stream).ConfigureAwait(false))
            {
                ContentType = backend.OutputContentType;
                opened();
                await stream.ConfigureAwait(false);
                return;
            }
        }
        _cts.Token.ThrowIfCancellationRequested();
        if (found) Fail(502, $"{Request!.Kind} transcoding failed");
        else Fail(503, $"No {Request!.Kind} transcode backend available");
    }

    // Turns a synchronous exception into a failed task.
    private async Task StreamAsync(IMediaTranscodeBackend backend) =>
        await backend.StreamAsync(Request!, _pipe.Writer.AsStream(leaveOpen: true), _cts.Token).ConfigureAwait(false);

    /// <summary>Waits for the first output. Returns false if the backend ended or failed without any.</summary>
    private async Task<bool> HasDataAsync(Task backend)
    {
        var read = _pipe.Reader.ReadAsync(CancellationToken.None).AsTask();
        await Task.WhenAny(backend, read).ConfigureAwait(false);
        if (!read.IsCompleted) _pipe.Reader.CancelPendingRead();
        var buffer = (await read.ConfigureAwait(false)).Buffer;
        var hasData = !buffer.IsEmpty;
        _pipe.Reader.AdvanceTo(buffer.Start);
        if (hasData) return true;
        // Cancel() also ends the read. Wait until the backend has released its resources.
        try { await backend.ConfigureAwait(false); }
        catch { /* Try the next backend. */ }
        return false;
    }

    protected override void GetResponseHeaders(CefResponse response, out long responseLength, out string redirectUrl)
    {
        redirectUrl = string.Empty;
        responseLength = StatusCode == 204 ? 0 : -1;
        response.Status = StatusCode;
        response.StatusText = _statusText;
        response.MimeType = ContentType;
        response.SetHeaderMap(new NameValueCollection
        {
            ["Cache-Control"] = "no-store",
            ["X-CefGlue-Retry-Frames"] = _retryFrames ? "1" : "0",
            ["Access-Control-Expose-Headers"] = "X-CefGlue-Retry-Frames",
            ["Accept-Ranges"] = "none",
            ["Access-Control-Allow-Origin"] = "*"
        });
    }

    protected override bool Skip(long bytesToSkip, out long bytesSkipped, CefResourceSkipCallback callback)
    {
        callback?.Dispose();
        bytesSkipped = -2;
        return false;
    }

    protected override bool Read(Stream response, int bytesToRead, out int bytesRead, CefResourceReadCallback callback)
    {
        callback?.Dispose();
        bytesRead = -1;
        return false;
    }

#pragma warning disable CS0618, CS0672
    protected override bool ReadResponse(Stream response, int bytesToRead, out int bytesRead, CefCallback callback)
    {
        bytesRead = ReadAvailable(response, bytesToRead, out var completed);
        if (bytesRead == 0 && !completed)
        {
            _ = ContinueWhenReadableAsync(callback);
            return true;
        }
        callback.Dispose();
        return bytesRead > 0;
    }
#pragma warning restore CS0618, CS0672

    internal int ReadAvailable(Stream destination, int maxBytes, out bool completed)
    {
        completed = _cts.IsCancellationRequested;
        if (completed || !_pipe.Reader.TryRead(out var result)) return 0;
        // Read every property before AdvanceTo: it returns the buffer to the pool.
        var size = (int)Math.Min(result.Buffer.Length, maxBytes);
        var data = result.Buffer.Slice(0, size);
        completed = result.IsCompleted && size == 0;
        foreach (var memory in data) destination.Write(memory.Span);
        _pipe.Reader.AdvanceTo(data.End);
        return size;
    }

    // CEF does not read again until the callback runs, so the pipe has one reader at a time.
    private async Task ContinueWhenReadableAsync(CefCallback callback)
    {
        using (callback)
        {
            var result = await _pipe.Reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            _pipe.Reader.AdvanceTo(result.Buffer.Start);
            if (_cts.IsCancellationRequested) callback.Cancel();
            else callback.Continue();
        }
    }

    protected override void Cancel()
    {
        _cts.Cancel();
        _pipe.Reader.CancelPendingRead();
    }

    internal void CancelForTesting() => Cancel();
}
