#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Xilium.CefGlue.Common.AudioTranscoding
{
    /// <summary>
    /// Cross-platform lossless Ogg/FLAC audio transcoding backend powered by an external FFmpeg executable
    /// resolved via <see cref="IFfmpegExecutableProvider"/>.
    /// </summary>
    internal sealed class FfmpegAudioTranscodeBackend : IAudioTranscodeBackend
    {
        public const string BackendId = "ffmpeg";

        private readonly IFfmpegExecutableProvider _provider;

        public FfmpegAudioTranscodeBackend(IFfmpegExecutableProvider? provider = null)
        {
            _provider = provider ?? FfmpegBinarySource.FromSystemPath();
        }

        public string Id => BackendId;
        public AudioBackendPlatform Platform => AudioBackendPlatform.Any;
        public string OutputContentType => "audio/ogg";

        public bool IsAvailable()
        {
            var path = _provider.ResolveExecutablePath();
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }

        public bool CanHandle(AudioTranscodeRequest request) => AudioTranscodeProcessHelper.CanHandleHttpAudio(request);

        public async Task StreamAsync(AudioTranscodeRequest request, Stream output, CancellationToken cancellationToken)
        {
            var ffmpegPath = _provider.ResolveExecutablePath();
            if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(ffmpegPath))
            {
                throw new InvalidOperationException("FFmpeg executable could not be resolved.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-reconnect");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_streamed");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_delay_max");
            psi.ArgumentList.Add("5");

            var formattedHeaders = BuildSanitizedHeaders(request.Headers);
            if (!string.IsNullOrEmpty(formattedHeaders))
            {
                psi.ArgumentList.Add("-headers");
                psi.ArgumentList.Add(formattedHeaders);
            }

            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(request.SourceUrl.AbsoluteUri);
            psi.ArgumentList.Add("-vn");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("flac");
            psi.ArgumentList.Add("-compression_level");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-page_duration");
            psi.ArgumentList.Add("100000");
            psi.ArgumentList.Add("-flush_packets");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("ogg");
            psi.ArgumentList.Add("pipe:1");

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start FFmpeg process at '{ffmpegPath}'.");

            using var cancelRegistration = cancellationToken.Register(() => AudioTranscodeProcessHelper.TryKillProcess(process));
            var stderrTask = AudioTranscodeProcessHelper.DrainStderrAsync(process.StandardError);
            try
            {
                await AudioTranscodeProcessHelper.PumpStdoutAsync(process.StandardOutput.BaseStream, output, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                AudioTranscodeProcessHelper.TryKillProcess(process);
                try { await stderrTask.ConfigureAwait(false); } catch { }
            }
        }

        internal static string BuildSanitizedHeaders(IReadOnlyDictionary<string, string>? headers)
        {
            if (headers == null || headers.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var kv in headers)
            {
                if (!string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(kv.Key, "Referer", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(kv.Key, "Origin", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(kv.Key, "Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var cleanValue = (kv.Value ?? string.Empty)
                    .Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal)
                    .Replace("\0", string.Empty, StringComparison.Ordinal)
                    .Trim();
                if (!string.IsNullOrEmpty(cleanValue))
                {
                    sb.Append(kv.Key).Append(": ").Append(cleanValue).Append("\r\n");
                }
            }

            return sb.ToString();
        }
    }
}
