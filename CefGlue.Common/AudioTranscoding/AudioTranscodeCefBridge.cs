#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xilium.CefGlue.Common.Shared.AudioTranscoding;

namespace Xilium.CefGlue.Common.Handlers
{
    public partial class RequestHandler
    {
        internal CefResourceRequestHandler? HandleGetResourceRequestHandler(CefBrowser browser, CefFrame frame, CefRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
            => GetResourceRequestHandler(browser, frame, request, isNavigation, isDownload, requestInitiator, ref disableDefaultHandling);

        internal bool HandleOnBeforeBrowse(CefBrowser browser, CefFrame frame, CefRequest request, bool userGesture, bool isRedirect)
            => OnBeforeBrowse(browser, frame, request, userGesture, isRedirect);

        internal bool HandleOnOpenUrlFromTab(CefBrowser browser, CefFrame frame, string targetUrl, CefWindowOpenDisposition targetDisposition, bool userGesture)
            => OnOpenUrlFromTab(browser, frame, targetUrl, targetDisposition, userGesture);

        internal bool HandleGetAuthCredentials(CefBrowser browser, string originUrl, bool isProxy, string host, int port, string realm, string scheme, CefAuthCallback callback)
            => GetAuthCredentials(browser, originUrl, isProxy, host, port, realm, scheme, callback);

        internal bool HandleOnCertificateError(CefBrowser browser, CefErrorCode certError, string requestUrl, CefSslInfo sslInfo, CefCallback callback)
            => OnCertificateError(browser, certError, requestUrl, sslInfo, callback);

        internal bool HandleOnSelectClientCertificate(CefBrowser browser, bool isProxy, string host, int port, CefX509Certificate[] certificates, CefSelectClientCertificateCallback callback)
            => OnSelectClientCertificate(browser, isProxy, host, port, certificates, callback);

        internal void HandleOnRenderViewReady(CefBrowser browser)
            => OnRenderViewReady(browser);

        internal void HandleOnRenderProcessTerminated(CefBrowser browser, CefTerminationStatus status, int errorCode, string error)
            => OnRenderProcessTerminated(browser, status, errorCode, error);

        internal bool HandleOnRenderProcessUnresponsive(CefBrowser browser, CefUnresponsiveProcessCallback callback)
            => OnRenderProcessUnresponsive(browser, callback);

        internal void HandleOnRenderProcessResponsive(CefBrowser browser)
            => OnRenderProcessResponsive(browser);

        internal void HandleOnDocumentAvailableInMainFrame(CefBrowser browser)
            => OnDocumentAvailableInMainFrame(browser);
    }
}

namespace Xilium.CefGlue.Common.AudioTranscoding
{
    /// <summary>
    /// Process-wide lazy CEF audio transcoding coordinator.
    /// No TCP ports, background threads, or OS codec probes run until the first actual audio stream request arrives.
    /// </summary>
    internal static class AudioTranscodeService
    {
        public const string SameOriginStreamPath = "/__cefglue_audio_stream";

        private static readonly object SyncLock = new();
        private static readonly ConditionalWeakTable<ICefBrowserHost, CefRequestHandler> DelegatingHandlers = new();

        private static string? _token;
        private static IAudioTranscodeBackendResolver? _resolver;
        private static AudioTranscodeOptions? _activeOptionsSnapshot;
        private static int _interceptedRequestCount;
        private static int _committedStreamCount;
        private static string _lastRequestSummary = string.Empty;

        static AudioTranscodeService()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        }

        internal static bool IsResolverInitialized
        {
            get
            {
                lock (SyncLock)
                {
                    return _resolver != null;
                }
            }
        }

        public static void ConfigureBrowserExtraInfo(CefDictionaryValue extraInfo)
        {
            if (extraInfo != null && TryGetActiveToken(out var token) && !string.IsNullOrEmpty(token))
            {
                extraInfo.SetString(AudioTranscodeRenderSide.TokenExtraInfoKey, token);
            }
        }

        public static CefRequestHandler? GetRequestHandler(ICefBrowserHost owner)
        {
            if (CefRuntimeLoader.AudioTranscode?.Enabled != true)
            {
                return owner.RequestHandler;
            }

            return DelegatingHandlers.GetValue(owner, static h => new AudioTranscodeDelegatingRequestHandler(h));
        }

        public static bool TryGetActiveToken(out string? token)
        {
            var options = CefRuntimeLoader.AudioTranscode;
            if (options == null || !options.Enabled)
            {
                token = null;
                return false;
            }

            lock (SyncLock)
            {
                options = CefRuntimeLoader.AudioTranscode;
                if (options == null || !options.Enabled)
                {
                    token = null;
                    return false;
                }

                if (!ReferenceEquals(_activeOptionsSnapshot, options))
                {
                    _resolver = null;
                    _activeOptionsSnapshot = options;
                }

                _token ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                token = _token;
                return true;
            }
        }

        public static bool TryCreateResourceHandler(CefRequest request, out CefResourceHandler? handler)
        {
            handler = null;
            if (request == null)
            {
                return false;
            }

            var headers = request.GetHeaderMap();
            return TryCreateResourceHandlerForUrl(
                request.Url,
                request.Method,
                headers?.Get("User-Agent"),
                headers?.Get("Referer"),
                headers?.Get("Origin"),
                out handler);
        }

        internal static bool TryCreateResourceHandlerForUrl(
            string? rawUrl,
            string? method,
            string? userAgent,
            string? headerReferer,
            string? origin,
            out CefResourceHandler? handler)
        {
            handler = null;
            if (string.IsNullOrEmpty(rawUrl) ||
                !rawUrl.Contains(SameOriginStreamPath, StringComparison.Ordinal) ||
                !TryGetActiveToken(out var activeToken) ||
                string.IsNullOrEmpty(activeToken))
            {
                return false;
            }

            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.AbsolutePath, SameOriginStreamPath, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(uri.Query))
            {
                return false;
            }

            var query = ParseQuery(uri.Query);
            if (!query.TryGetValue("token", out var token) || !FixedTimeEqualsAscii(token, activeToken))
            {
                return false;
            }

            Interlocked.Increment(ref _interceptedRequestCount);
            Volatile.Write(ref _lastRequestSummary, $"{method ?? "GET"} {uri.AbsolutePath}{uri.Query}");

            if (!query.TryGetValue("url", out var rawSourceUrl) ||
                !Uri.TryCreate(rawSourceUrl, UriKind.Absolute, out var sourceUrl) ||
                (!sourceUrl.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !sourceUrl.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(sourceUrl.AbsolutePath, SameOriginStreamPath, StringComparison.Ordinal))
            {
                handler = AudioTranscodeResourceHandler.CreateStaticError(400, "Bad Request", "Invalid or unsupported url");
                return true;
            }

            var mediaKind = query.TryGetValue("media", out var mediaParam) &&
                            string.Equals(mediaParam, "video", StringComparison.OrdinalIgnoreCase)
                ? MediaTranscodeKind.Video
                : MediaTranscodeKind.Audio;

            if (mediaKind == MediaTranscodeKind.Video)
            {
                handler = AudioTranscodeResourceHandler.CreateStaticError(415, "Unsupported Media Type", "Video transcoding is disabled");
                return true;
            }

            var forwardHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                forwardHeaders["User-Agent"] = userAgent;
            }

            if (query.TryGetValue("referer", out var queryReferer) && !string.IsNullOrWhiteSpace(queryReferer))
            {
                forwardHeaders["Referer"] = queryReferer;
            }
            else if (!string.IsNullOrWhiteSpace(headerReferer))
            {
                forwardHeaders["Referer"] = headerReferer;
            }

            if (!string.IsNullOrWhiteSpace(origin) && !origin.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                forwardHeaders["Origin"] = origin;
            }

            query.TryGetValue("codec", out var codecHint);
            var transcodeRequest = new AudioTranscodeRequest(sourceUrl, forwardHeaders, codecHint, mediaKind);
            var resolver = GetOrCreateResolverLazy();

            handler = new AudioTranscodeResourceHandler(
                resolver,
                transcodeRequest,
                onStreamCommitted: () => Interlocked.Increment(ref _committedStreamCount));
            return true;
        }

        private static IAudioTranscodeBackendResolver GetOrCreateResolverLazy()
        {
            lock (SyncLock)
            {
                var options = CefRuntimeLoader.AudioTranscode ?? new AudioTranscodeOptions();
                if (_resolver == null || !ReferenceEquals(_activeOptionsSnapshot, options))
                {
                    _resolver = CreateResolver(options);
                    _activeOptionsSnapshot = options;
                }

                return _resolver;
            }
        }

        public static IAudioTranscodeBackendResolver CreateResolver(AudioTranscodeOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            var backends = new List<IAudioTranscodeBackend>();
            if (options.CustomBackends is { Count: > 0 })
            {
                backends.AddRange(options.CustomBackends);
            }

            backends.Add(new WindowsMediaFoundationBackend());
            backends.Add(new LinuxGStreamerBackend());
            backends.Add(new FfmpegAudioTranscodeBackend(options.FfmpegSource));

            return new AudioTranscodeBackendResolver(backends, options.Preference);
        }

        public static string GetDebugStats()
        {
            lock (SyncLock)
            {
                return $"lazyInit={_resolver != null}, reqs={Volatile.Read(ref _interceptedRequestCount)}, committed={Volatile.Read(ref _committedStreamCount)}, last={Volatile.Read(ref _lastRequestSummary)}";
            }
        }

        public static void Shutdown()
        {
            lock (SyncLock)
            {
                _resolver = null;
                _activeOptionsSnapshot = null;
                _token = null;
                Interlocked.Exchange(ref _interceptedRequestCount, 0);
                Interlocked.Exchange(ref _committedStreamCount, 0);
                Volatile.Write(ref _lastRequestSummary, string.Empty);
            }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var trimmed = query.StartsWith('?') ? query.Substring(1) : query;
            foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq < 0)
                {
                    result[Uri.UnescapeDataString(part)] = string.Empty;
                }
                else
                {
                    var key = Uri.UnescapeDataString(part.Substring(0, eq).Replace('+', ' '));
                    var value = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                    result[key] = value;
                }
            }

            return result;
        }

        private static bool FixedTimeEqualsAscii(string a, string b)
        {
            var aBytes = Encoding.UTF8.GetBytes(a);
            var bBytes = Encoding.UTF8.GetBytes(b);
            return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
        }
    }

    /// <summary>
    /// Asynchronous streaming <see cref="CefResourceHandler"/> that streams transcoded audio
    /// directly from <see cref="IAudioTranscodeBackend"/> into CEF with 1-shot failover and
    /// immediate backend cancellation when CEF cancels the request.
    /// </summary>
    internal sealed class AudioTranscodeResourceHandler : CefResourceHandler
    {
        private readonly IAudioTranscodeBackendResolver? _resolver;
        private readonly AudioTranscodeRequest? _request;
        private readonly Action? _onStreamCommitted;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<byte[]> _chunks = new();
        private readonly object _stateLock = new();

        private byte[]? _currentChunk;
        private int _currentOffset;
        private bool _eof;
        private CefCallback? _pendingReadCallback;
        private int _statusCode = 200;
        private string _statusText = "OK";
        private string _contentType = "audio/ogg";
        private int _cancelled;

        public AudioTranscodeResourceHandler(
            IAudioTranscodeBackendResolver resolver,
            AudioTranscodeRequest request,
            Action? onStreamCommitted = null)
        {
            _resolver = resolver;
            _request = request;
            _onStreamCommitted = onStreamCommitted;
        }

        private AudioTranscodeResourceHandler(int statusCode, string statusText, string errorBody)
        {
            _statusCode = statusCode;
            _statusText = statusText;
            _contentType = "text/plain; charset=utf-8";
            if (!string.IsNullOrEmpty(errorBody))
            {
                _chunks.Enqueue(Encoding.UTF8.GetBytes(errorBody));
            }
            _eof = true;
        }

        internal int StatusCode => _statusCode;
        internal string ContentType => _contentType;

        public static AudioTranscodeResourceHandler CreateStaticError(int statusCode, string statusText, string errorBody)
            => new(statusCode, statusText, errorBody);

        protected override bool Open(CefRequest request, out bool handleRequest, CefCallback callback)
        {
            request?.Dispose();

            if (_resolver == null || _request == null)
            {
                callback?.Dispose();
                handleRequest = true;
                return true;
            }

            handleRequest = false;
            _ = Task.Run(() => StreamFromBackendsAsync(callback));
            return true;
        }

        internal Task StartForTestingAsync(Action onHeadersReady)
            => StreamFromBackendsCoreAsync(onHeadersReady);

        internal int DrainAvailableForTesting(Stream destination, int maxBytes = 65536)
        {
            lock (_stateLock)
            {
                if (_currentChunk == null || _currentOffset >= _currentChunk.Length)
                {
                    _currentChunk = _chunks.TryDequeue(out var next) ? next : null;
                    _currentOffset = 0;
                }

                if (_currentChunk == null)
                {
                    return 0;
                }

                var toCopy = Math.Min(_currentChunk.Length - _currentOffset, maxBytes);
                destination.Write(_currentChunk, _currentOffset, toCopy);
                _currentOffset += toCopy;
                return toCopy;
            }
        }

        internal void CancelForTesting() => Cancel();

        private Task StreamFromBackendsAsync(CefCallback? openCallback)
        {
            return StreamFromBackendsCoreAsync(() =>
            {
                try { openCallback?.Continue(); } catch { }
                try { openCallback?.Dispose(); } catch { }
            }, () =>
            {
                try { openCallback?.Cancel(); } catch { }
                try { openCallback?.Dispose(); } catch { }
            });
        }

        private async Task StreamFromBackendsCoreAsync(Action onOpenContinue, Action? onOpenCancel = null)
        {
            var openCompleted = false;

            void CompleteOpen(int status, string statusText, string contentType)
            {
                if (openCompleted)
                {
                    return;
                }

                openCompleted = true;
                _statusCode = status;
                _statusText = statusText;
                _contentType = contentType;
                onOpenContinue();
            }

            try
            {
                var candidates = _resolver!.ResolveCandidates(_request!);
                if (candidates.Count == 0)
                {
                    _chunks.Enqueue(Encoding.UTF8.GetBytes("No audio transcode backend available"));
                    CompleteOpen(503, "Service Unavailable", "text/plain; charset=utf-8");
                    return;
                }

                var maxAttempts = Math.Min(candidates.Count, 2);
                var committed = false;

                for (var i = 0; i < maxAttempts && !_cts.IsCancellationRequested; i++)
                {
                    var backend = candidates[i];
                    var sink = new QueueStreamingSink(this, () =>
                    {
                        committed = true;
                        _onStreamCommitted?.Invoke();
                        CompleteOpen(200, "OK", backend.OutputContentType);
                    });

                    try
                    {
                        await backend.StreamAsync(_request!, sink, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        if (committed)
                        {
                            break;
                        }
                        continue;
                    }

                    if (committed)
                    {
                        break;
                    }
                }

                if (!committed && !_cts.IsCancellationRequested)
                {
                    _chunks.Enqueue(Encoding.UTF8.GetBytes("Audio transcoding failed"));
                    CompleteOpen(502, "Bad Gateway", "text/plain; charset=utf-8");
                }
            }
            catch (OperationCanceledException)
            {
                if (!openCompleted)
                {
                    openCompleted = true;
                    onOpenCancel?.Invoke();
                }
            }
            catch
            {
                if (!openCompleted)
                {
                    _chunks.Enqueue(Encoding.UTF8.GetBytes("Audio transcoding failed"));
                    CompleteOpen(502, "Bad Gateway", "text/plain; charset=utf-8");
                }
            }
            finally
            {
                if (!openCompleted)
                {
                    onOpenCancel?.Invoke();
                }
                MarkEofAndSignal();
            }
        }

        private async ValueTask EnqueueChunkWithBackpressureAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            _chunks.Enqueue(data.ToArray());
            SignalPendingRead();

            while (_chunks.Count > 64 && !ct.IsCancellationRequested)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }

        protected override void GetResponseHeaders(CefResponse response, out long responseLength, out string redirectUrl)
        {
            redirectUrl = string.Empty;
            responseLength = -1;
            response.Status = _statusCode;
            response.StatusText = _statusText;
            response.MimeType = _contentType;
            response.SetHeaderMap(new NameValueCollection
            {
                ["Cache-Control"] = "no-store",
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
            lock (_stateLock)
            {
                if (_currentChunk == null || _currentOffset >= _currentChunk.Length)
                {
                    _currentChunk = _chunks.TryDequeue(out var next) ? next : null;
                    _currentOffset = 0;
                }

                if (_currentChunk != null)
                {
                    var toCopy = Math.Min(_currentChunk.Length - _currentOffset, bytesToRead);
                    response.Write(_currentChunk, _currentOffset, toCopy);
                    _currentOffset += toCopy;
                    bytesRead = toCopy;
                    callback.Dispose();
                    return true;
                }

                if (_eof || Volatile.Read(ref _cancelled) != 0)
                {
                    bytesRead = 0;
                    callback.Dispose();
                    return false;
                }

                _pendingReadCallback?.Dispose();
                _pendingReadCallback = callback;
                bytesRead = 0;
                return true;
            }
        }
#pragma warning restore CS0618, CS0672

        protected override void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) != 0)
            {
                return;
            }

            try { _cts.Cancel(); } catch { }
            MarkEofAndSignal();
        }

        private void SignalPendingRead()
        {
            CefCallback? cb;
            lock (_stateLock)
            {
                cb = _pendingReadCallback;
                _pendingReadCallback = null;
            }

            if (cb != null)
            {
                try { cb.Continue(); } catch { }
                try { cb.Dispose(); } catch { }
            }
        }

        private void MarkEofAndSignal()
        {
            CefCallback? cb;
            lock (_stateLock)
            {
                _eof = true;
                cb = _pendingReadCallback;
                _pendingReadCallback = null;
            }

            if (cb != null)
            {
                try { cb.Continue(); } catch { }
                try { cb.Dispose(); } catch { }
            }
        }

        private sealed class QueueStreamingSink(AudioTranscodeResourceHandler owner, Action onFirstWrite) : Stream
        {
            private bool _committed;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (buffer.Length == 0)
                {
                    return;
                }

                await owner.EnqueueChunkWithBackpressureAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (!_committed)
                {
                    _committed = true;
                    onFirstWrite();
                }
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    internal sealed class AudioTranscodeResourceRequestHandler(CefResourceHandler resourceHandler) : CefResourceRequestHandler
    {
        protected override CefCookieAccessFilter? GetCookieAccessFilter(CefBrowser browser, CefFrame frame, CefRequest request) => null;
        protected override CefResourceHandler GetResourceHandler(CefBrowser browser, CefFrame frame, CefRequest request) => resourceHandler;
    }

    internal sealed class AudioTranscodeDelegatingRequestHandler(ICefBrowserHost owner) : CefRequestHandler
    {
        protected override CefResourceRequestHandler? GetResourceRequestHandler(
            CefBrowser browser, CefFrame frame, CefRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
        {
            if (AudioTranscodeService.TryCreateResourceHandler(request, out var audioHandler) && audioHandler != null)
            {
                return new AudioTranscodeResourceRequestHandler(audioHandler);
            }

            return owner.RequestHandler?.HandleGetResourceRequestHandler(browser, frame, request, isNavigation, isDownload, requestInitiator, ref disableDefaultHandling);
        }

        protected override bool OnBeforeBrowse(CefBrowser browser, CefFrame frame, CefRequest request, bool userGesture, bool isRedirect)
            => owner.RequestHandler?.HandleOnBeforeBrowse(browser, frame, request, userGesture, isRedirect) ?? base.OnBeforeBrowse(browser, frame, request, userGesture, isRedirect);

        protected override bool OnOpenUrlFromTab(CefBrowser browser, CefFrame frame, string targetUrl, CefWindowOpenDisposition targetDisposition, bool userGesture)
            => owner.RequestHandler?.HandleOnOpenUrlFromTab(browser, frame, targetUrl, targetDisposition, userGesture) ?? base.OnOpenUrlFromTab(browser, frame, targetUrl, targetDisposition, userGesture);

        protected override bool GetAuthCredentials(CefBrowser browser, string originUrl, bool isProxy, string host, int port, string realm, string scheme, CefAuthCallback callback)
            => owner.RequestHandler?.HandleGetAuthCredentials(browser, originUrl, isProxy, host, port, realm, scheme, callback) ?? base.GetAuthCredentials(browser, originUrl, isProxy, host, port, realm, scheme, callback);

        protected override bool OnCertificateError(CefBrowser browser, CefErrorCode certError, string requestUrl, CefSslInfo sslInfo, CefCallback callback)
            => owner.RequestHandler?.HandleOnCertificateError(browser, certError, requestUrl, sslInfo, callback) ?? base.OnCertificateError(browser, certError, requestUrl, sslInfo, callback);

        protected override bool OnSelectClientCertificate(CefBrowser browser, bool isProxy, string host, int port, CefX509Certificate[] certificates, CefSelectClientCertificateCallback callback)
            => owner.RequestHandler?.HandleOnSelectClientCertificate(browser, isProxy, host, port, certificates, callback) ?? base.OnSelectClientCertificate(browser, isProxy, host, port, certificates, callback);

        protected override void OnRenderViewReady(CefBrowser browser)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnRenderViewReady(browser);
            else base.OnRenderViewReady(browser);
        }

        protected override void OnRenderProcessTerminated(CefBrowser browser, CefTerminationStatus status, int error_code, string error)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnRenderProcessTerminated(browser, status, error_code, error);
            else base.OnRenderProcessTerminated(browser, status, error_code, error);
        }

        protected override bool OnRenderProcessUnresponsive(CefBrowser browser, CefUnresponsiveProcessCallback callback)
            => owner.RequestHandler?.HandleOnRenderProcessUnresponsive(browser, callback) ?? base.OnRenderProcessUnresponsive(browser, callback);

        protected override void OnRenderProcessResponsive(CefBrowser browser)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnRenderProcessResponsive(browser);
            else base.OnRenderProcessResponsive(browser);
        }

        protected override void OnDocumentAvailableInMainFrame(CefBrowser browser)
        {
            if (owner.RequestHandler != null) owner.RequestHandler.HandleOnDocumentAvailableInMainFrame(browser);
            else base.OnDocumentAvailableInMainFrame(browser);
        }
    }
}
