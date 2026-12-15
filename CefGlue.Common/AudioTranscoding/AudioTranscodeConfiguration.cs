#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common
{
    public static partial class CefRuntimeLoader
    {
        /// <summary>
        /// Process-wide configuration for lazy audio transcoding (Windows: Media Foundation / FFmpeg,
        /// Linux: GStreamer / FFmpeg). Configure once at startup before creating browsers.
        /// Audio-only transcoding is supported; video transcoding remains disabled.
        /// </summary>
        public static AudioTranscoding.AudioTranscodeOptions AudioTranscode { get; set; } = new();
    }
}

namespace Xilium.CefGlue.Common.AudioTranscoding
{
    public enum AudioBackendPlatform
    {
        Any,
        Windows,
        Linux
    }

    public enum AudioBackendPreference
    {
        /// <summary>OS-native codec first (Windows: Media Foundation, Linux: GStreamer), then FFmpeg fallback.</summary>
        OsCodecThenFfmpeg,

        /// <summary>OS-native codec only; FFmpeg is never used.</summary>
        OsCodecOnly,

        /// <summary>FFmpeg first, then OS-native codec fallback.</summary>
        FfmpegThenOsCodec,

        /// <summary>FFmpeg only; OS-native codecs are not used.</summary>
        FfmpegOnly
    }

    /// <summary>
    /// Identifies the media kind requested for transcoding.
    /// Only <see cref="Audio"/> is implemented; <see cref="Video"/> is reserved and disabled.
    /// </summary>
    public enum MediaTranscodeKind
    {
        Audio,
        Video
    }

    public sealed record AudioTranscodeRequest(
        Uri SourceUrl,
        IReadOnlyDictionary<string, string> Headers,
        string? RequestedCodecHint = null,
        MediaTranscodeKind MediaKind = MediaTranscodeKind.Audio);

    public interface IFfmpegExecutableProvider
    {
        string? ResolveExecutablePath();
    }

    public interface IAudioTranscodeBackend
    {
        string Id { get; }
        AudioBackendPlatform Platform { get; }
        string OutputContentType { get; }
        bool IsAvailable();
        bool CanHandle(AudioTranscodeRequest request);
        Task StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken cancellationToken);
    }

    public interface IAudioTranscodeBackendResolver
    {
        IAudioTranscodeBackend? Resolve(AudioTranscodeRequest request);
        IReadOnlyList<IAudioTranscodeBackend> ResolveCandidates(AudioTranscodeRequest request);
    }

    public sealed class AudioTranscodeOptions
    {
        public bool Enabled { get; set; }
        public AudioBackendPreference Preference { get; set; } = AudioBackendPreference.OsCodecThenFfmpeg;
        public IFfmpegExecutableProvider? FfmpegSource { get; set; }

        /// <summary>Reserved for future video transcoding; currently disabled.</summary>
        public bool EnableVideo { get; set; }

        public IReadOnlyList<IAudioTranscodeBackend>? CustomBackends { get; set; }
    }

    /// <summary>
    /// Factory methods for resolving an FFmpeg binary from disk path, embedded assembly resource,
    /// arbitrary stream (e.g. Avalonia assets), system PATH, or chained fallbacks.
    /// </summary>
    public static class FfmpegBinarySource
    {
        public static IFfmpegExecutableProvider FromFilePath(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be null or whitespace.", nameof(filePath));
            }

            return new FilePathFfmpegProvider(filePath);
        }

        public static IFfmpegExecutableProvider FromEmbeddedResource(
            Assembly assembly,
            string resourceName,
            string? extractionDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            if (string.IsNullOrWhiteSpace(resourceName))
            {
                throw new ArgumentException("Resource name must not be null or whitespace.", nameof(resourceName));
            }

            var cacheKey = $"{assembly.GetName().Name ?? "asm"}_{assembly.GetName().Version}_{resourceName}";
            return new StreamExtractionFfmpegProvider(
                () => assembly.GetManifestResourceStream(resourceName),
                cacheKey,
                extractionDirectory);
        }

        public static IFfmpegExecutableProvider FromStream(
            Func<Stream> streamFactory,
            string cacheKey,
            string? extractionDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(streamFactory);
            if (string.IsNullOrWhiteSpace(cacheKey))
            {
                throw new ArgumentException("Cache key must not be null or whitespace.", nameof(cacheKey));
            }

            return new StreamExtractionFfmpegProvider(() => streamFactory(), cacheKey, extractionDirectory);
        }

        public static IFfmpegExecutableProvider FromSystemPath() => new SystemPathFfmpegProvider();

        public static IFfmpegExecutableProvider Chain(params IFfmpegExecutableProvider[] providers)
        {
            ArgumentNullException.ThrowIfNull(providers);
            return new ChainedFfmpegProvider(providers);
        }

        private sealed class FilePathFfmpegProvider(string filePath) : IFfmpegExecutableProvider
        {
            public string? ResolveExecutablePath()
            {
                try
                {
                    var fullPath = Path.GetFullPath(filePath);
                    return File.Exists(fullPath) ? fullPath : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        private sealed class SystemPathFfmpegProvider : IFfmpegExecutableProvider
        {
            private readonly object _lock = new();
            private bool _probed;
            private string? _cachedPath;

            public string? ResolveExecutablePath()
            {
                lock (_lock)
                {
                    if (_probed && (_cachedPath == null || File.Exists(_cachedPath)))
                    {
                        return _cachedPath;
                    }

                    _cachedPath = AudioTranscodeProcessHelper.FindExecutableInPath(
                        OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                    _probed = true;
                    return _cachedPath;
                }
            }
        }

        private sealed class ChainedFfmpegProvider(IFfmpegExecutableProvider[] providers) : IFfmpegExecutableProvider
        {
            public string? ResolveExecutablePath()
            {
                foreach (var provider in providers)
                {
                    var path = provider?.ResolveExecutablePath();
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        return path;
                    }
                }

                return null;
            }
        }

        private sealed class StreamExtractionFfmpegProvider(
            Func<Stream?> streamFactory,
            string cacheKey,
            string? extractionDirectory) : IFfmpegExecutableProvider
        {
            private readonly object _lock = new();
            private string? _cachedPath;

            public string? ResolveExecutablePath()
            {
                lock (_lock)
                {
                    if (_cachedPath != null && File.Exists(_cachedPath))
                    {
                        return _cachedPath;
                    }

                    var fileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                    var targetDir = !string.IsNullOrWhiteSpace(extractionDirectory)
                        ? extractionDirectory!
                        : Path.Combine(Path.GetTempPath(), "CefGlue", "ffmpeg", SanitizeCacheKey(cacheKey));

                    var targetPath = Path.Combine(targetDir, fileName);

                    using var sourceStream = streamFactory();
                    if (sourceStream == null)
                    {
                        return null;
                    }

                    if (File.Exists(targetPath))
                    {
                        try
                        {
                            if (sourceStream.CanSeek && new FileInfo(targetPath).Length == sourceStream.Length)
                            {
                                EnsureExecutablePermission(targetPath);
                                _cachedPath = targetPath;
                                return targetPath;
                            }
                        }
                        catch
                        {
                        }
                    }

                    Directory.CreateDirectory(targetDir);
                    var tempPath = Path.Combine(targetDir, $"{fileName}.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            sourceStream.CopyTo(fs);
                        }

                        EnsureExecutablePermission(tempPath);

                        try
                        {
                            File.Move(tempPath, targetPath, overwrite: true);
                        }
                        catch (IOException) when (File.Exists(targetPath))
                        {
                            TryDelete(tempPath);
                        }

                        EnsureExecutablePermission(targetPath);
                        _cachedPath = targetPath;
                        return targetPath;
                    }
                    catch
                    {
                        TryDelete(tempPath);
                        return File.Exists(targetPath) ? targetPath : null;
                    }
                }
            }

            private static void EnsureExecutablePermission(string path)
            {
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(
                            path,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }
                    catch
                    {
                    }
                }
            }

            private static string SanitizeCacheKey(string key)
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
                var sb = new StringBuilder(32);
                foreach (var c in key)
                {
                    if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                    {
                        sb.Append(c);
                        if (sb.Length >= 24)
                        {
                            break;
                        }
                    }
                }

                if (sb.Length > 0)
                {
                    sb.Append('_');
                }

                sb.Append(Convert.ToHexString(hash, 0, 8).ToLowerInvariant());
                return sb.ToString();
            }

            private static void TryDelete(string path)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch
                {
                }
            }
        }
    }

    public sealed class AudioTranscodeBackendResolver : IAudioTranscodeBackendResolver
    {
        private readonly IReadOnlyList<IAudioTranscodeBackend> _backends;
        private readonly AudioBackendPreference _preference;
        private readonly AudioBackendPlatform _currentPlatform;

        public AudioTranscodeBackendResolver(
            IReadOnlyList<IAudioTranscodeBackend> backends,
            AudioBackendPreference preference,
            AudioBackendPlatform? currentPlatformOverride = null)
        {
            ArgumentNullException.ThrowIfNull(backends);
            _backends = backends;
            _preference = preference;
            _currentPlatform = currentPlatformOverride ?? DetectCurrentPlatform();
        }

        public IAudioTranscodeBackend? Resolve(AudioTranscodeRequest request)
        {
            var candidates = ResolveCandidates(request);
            return candidates.Count > 0 ? candidates[0] : null;
        }

        public IReadOnlyList<IAudioTranscodeBackend> ResolveCandidates(AudioTranscodeRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (request.MediaKind != MediaTranscodeKind.Audio)
            {
                return Array.Empty<IAudioTranscodeBackend>();
            }

            var osBackends = new List<IAudioTranscodeBackend>();
            var ffmpegBackends = new List<IAudioTranscodeBackend>();

            foreach (var backend in _backends)
            {
                if (backend == null || (backend.Platform != AudioBackendPlatform.Any && backend.Platform != _currentPlatform))
                {
                    continue;
                }

                if (backend is FfmpegAudioTranscodeBackend ||
                    string.Equals(backend.Id, FfmpegAudioTranscodeBackend.BackendId, StringComparison.OrdinalIgnoreCase))
                {
                    ffmpegBackends.Add(backend);
                }
                else
                {
                    osBackends.Add(backend);
                }
            }

            var ordered = new List<IAudioTranscodeBackend>();
            switch (_preference)
            {
                case AudioBackendPreference.OsCodecThenFfmpeg:
                    ordered.AddRange(osBackends);
                    ordered.AddRange(ffmpegBackends);
                    break;
                case AudioBackendPreference.OsCodecOnly:
                    ordered.AddRange(osBackends);
                    break;
                case AudioBackendPreference.FfmpegThenOsCodec:
                    ordered.AddRange(ffmpegBackends);
                    ordered.AddRange(osBackends);
                    break;
                case AudioBackendPreference.FfmpegOnly:
                    ordered.AddRange(ffmpegBackends);
                    break;
            }

            var result = new List<IAudioTranscodeBackend>(ordered.Count);
            foreach (var candidate in ordered)
            {
                try
                {
                    if (candidate.IsAvailable() && candidate.CanHandle(request))
                    {
                        result.Add(candidate);
                    }
                }
                catch
                {
                }
            }

            return result;
        }

        private static AudioBackendPlatform DetectCurrentPlatform()
        {
            if (OperatingSystem.IsWindows()) return AudioBackendPlatform.Windows;
            if (OperatingSystem.IsLinux()) return AudioBackendPlatform.Linux;
            return AudioBackendPlatform.Any;
        }
    }

    /// <summary>
    /// Shared process, PATH lookup, and stream pumping helpers reused across transcoding backends.
    /// </summary>
    internal static class AudioTranscodeProcessHelper
    {
        public static bool CanHandleHttpAudio(AudioTranscodeRequest? request)
        {
            if (request == null || request.MediaKind != MediaTranscodeKind.Audio)
            {
                return false;
            }

            return request.SourceUrl.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   request.SourceUrl.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        public static string? FindExecutableInPath(string executableName)
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv))
            {
                return null;
            }

            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), executableName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        public static async Task PumpStdoutAsync(Stream stdout, Stream output, CancellationToken ct)
        {
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stdout.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
        }

        public static async Task DrainStderrAsync(StreamReader stderr)
        {
            var buffer = new char[1024];
            try
            {
                while (await stderr.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) > 0)
                {
                }
            }
            catch
            {
            }
        }

        public static void TryKillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
    }
}
